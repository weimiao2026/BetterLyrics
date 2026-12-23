// 2025/6/23 by Zhe Fang

using BetterLyrics.Core.Constants;
using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Messages.LyricsWindow;
using BetterLyrics.Core.Messages.Playback;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Extensions;
using BetterLyrics.WinUI3.Helpers;
using BetterLyrics.WinUI3.Hooks;
using BetterLyrics.WinUI3.Providers;
using BetterLyrics.WinUI3.UITest;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vanara.PInvoke;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;
using WinUIEx.Messaging;
using static Vanara.PInvoke.User32;
using Message = BetterLyrics.WinUI3.Constants.Message;

namespace BetterLyrics.WinUI3.Views;

public sealed partial class NowPlayingWindow : BaseWindow,
    IRecipient<CurrentIsPlayingChangedMessage>,
    IRecipient<AlbumArtBytesChangedMessage>,
    IRecipient<LyricsStyleColorConfigChangedMessage>,
    IRecipient<LyricsBackgroundColorConfigChangedMessage>,
    IRecipient<LyricsWindowPaletteConfigChangedMessage>,
    IRecipient<LyricsWindowAdaptToEnvironmentChangedMessage>,
    IRecipient<LyricsWindowShownInSwitchersChangedMessage>,
    IRecipient<LyricsWindowAlwaysOnTopChangedMessage>,
    IRecipient<LyricsWindowAlwaysOnTopPollingChangedMessage>,
    IRecipient<LyricsWindowLockConfigChangedMessage>,
    IRecipient<LyricsWindowPlayingBarConfigChangedMessage>,
    IRecipient<LyricsWindowWorkAreaConfigChangedMessage>,
    IRecipient<LyricsWindowNameChangedMessage>,
    IRecipient<LyricsWindowTaskbarPlacementChangedMessage>,
    IRecipient<LyricsWindowTitleBarAreaChangedMessage>
{
    private readonly Debouncer _albumArtThemeColorsDebounder = new();
    private readonly AsyncPoller _alwaysOnTopPoller = new();

    private readonly IAppUIThreadProvider _appUIThreadProvider = Ioc.Default.GetRequiredService<IAppUIThreadProvider>();

    private readonly IGsmtcService _gsmtcService = Ioc.Default.GetRequiredService<IGsmtcService>();

    private readonly ILogger<NowPlayingWindow> _logger = Ioc.Default.GetRequiredService<ILogger<NowPlayingWindow>>();

    private readonly ISettingsService _settingsService = Ioc.Default.GetRequiredService<ISettingsService>();
    private readonly AsyncPoller _underlayColorPoller = new();
    private readonly Debouncer _windowBoundsChangeDebouncer = new();

    private readonly IMonitorProvider _monitorProvider = Ioc.Default.GetRequiredService<IMonitorProvider>();

    private readonly ILyricsWindowVisibilityService _lyricsWindowVisibilityService = Ioc.Default.GetRequiredService<ILyricsWindowVisibilityService>();

    private readonly ITaskbarThumbnailProvider _taskbarThumbnailProvider = Ioc.Default.GetRequiredService<ITaskbarThumbnailProvider>();

    private AppColor _backdropAccentColor = Colors.Transparent;
    private OverlayInputHelper? _overlayInputHelper;
    private TaskbarHook? _taskbarHook;
    private WindowMessageMonitor? _wmm;
    private uint _taskbarButtonCreatedMsg;

    // 关闭时“停靠到屏幕外”以保持 Spout/NDI 输出的坐标（避免与任何显示器重叠）
    private const int ParkedOffsetX = 30000;

    // 停靠前用户设置的窗口位置；null 表示当前未停靠
    private AppRect? _parkedBounds;

    // 停靠前是否处于真全屏（退出全屏才能移动窗口，恢复时要还原）
    private bool _parkedWasFullScreen;

    // 正在执行停靠（切换 presenter 会同步触发 Changed，用这个标记避免把“全屏”设置写坏）
    private bool _parking;

    // 启动时静默停靠：用户上次关掉了这个窗口，但它还在对外输出，需要建出来但不出现在屏幕上
    private bool _parkOnStartup;

    protected override bool EnableAppThemeChangeSync => false;

    public LyricsWindowStatus LyricsWindowStatus { get; }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> OutputGuardTimes = new();

    public NowPlayingWindow(LyricsWindowStatus status, bool parkOnStartup = false)
    {
        InitializeComponent();
        _parkOnStartup = parkOnStartup;
        _wmm = new WindowMessageMonitor(this);
        _wmm.WindowMessageReceived += Wmm_WindowMessageReceived;
        _taskbarButtonCreatedMsg = User32.RegisterWindowMessage("TaskbarButtonCreated");

        LyricsWindowStatus = status;
        NowPlayingPage.LyricsWindowStatus = LyricsWindowStatus;

        this.Init(title: status.Name, titleBarHeightOption: TitleBarHeightOption.Collapsed,
            backdropType: BackdropType.Transparent);
        _windowManagerProvider.MoveAndResize(
            this,
            status.IsWorkArea ? status.GetAppBarBounds() : status.WindowBounds);

        AppWindow.Closing += AppWindow_Closing;

        // Spout/NDI 开关从“开”改成“关”时，如果窗口正为输出停靠在屏幕外，就把它真正关掉，避免留下一个看不见的空窗口。
        LyricsWindowStatus.PropertyChanged += LyricsWindowStatus_PropertyChanged;

        RequestUpdateAlbumArtThemeColors();

        LyricsWindowStatus.WindowState = LyricsWindowState.Opened;
        LyricsWindowStatus.HideReasons = LyricsWindowHideReason.None;
        LyricsWindowStatus.IsUserHidden = false;
        LyricsWindowStatus.IsMinimized = false;
    }

    private void Wmm_WindowMessageReceived(object? sender, WindowMessageEventArgs e)
    {
        var msgId = e.Message.MessageId;
        if (msgId == _taskbarButtonCreatedMsg)
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            _taskbarThumbnailProvider.InitializeButtons(hwnd);
            _taskbarThumbnailProvider.UpdatePlayPauseState(hwnd, _gsmtcService.CurrentIsPlaying);
        }
        else if (msgId == Message.WM_APPBAR_CALLBACK)
        {
            var notification = (Shell32.ABN)e.Message.WParam;

            switch (notification)
            {
                case Shell32.ABN.ABN_POSCHANGED:
                    // 位置发生变化
                    _windowManagerProvider.MoveAndResize(this, LyricsWindowStatus.GetAppBarBounds());
                    break;

                case Shell32.ABN.ABN_STATECHANGE:
                    // 状态（自动隐藏/置顶）发生了改变
                    _windowManagerProvider.MoveAndResize(this, LyricsWindowStatus.GetAppBarBounds());
                    break;

                case Shell32.ABN.ABN_FULLSCREENAPP:
                    // 有其他窗口进入或退出了全屏状态
                    // e.Message.LParam == 1 代表有窗口全屏
                    _windowManagerProvider.MoveAndResize(this, LyricsWindowStatus.GetAppBarBounds());
                    break;
            }

            e.Handled = true;
        }
        else if (msgId == (uint)WindowMessage.WM_COMMAND)
        {
            var commandId = (int)((e.Message.WParam >> 16) & 0xFFFF);
            if (commandId == Shell32.THBN_CLICKED)
            {
                var buttonId = (int)(e.Message.WParam & 0xFFFF);
                switch (buttonId)
                {
                    case TaskbarThumbnailProvider.THB_PREVIOUS:
                        _gsmtcService.PreviousAsync();
                        break;
                    case TaskbarThumbnailProvider.THB_PLAYPAUSE:
                        if (_gsmtcService.CurrentIsPlaying)
                        {
                            _gsmtcService.PauseAsync();
                        }
                        else
                        {
                            _gsmtcService.PlayAsync();
                        }
                        break;
                    case TaskbarThumbnailProvider.THB_NEXT:
                        _gsmtcService.NextAsync();
                        break;
                }
                e.Handled = true;
            }
        }
        else if (msgId == (uint)WindowMessage.WM_SIZE)
        {
            // AppWindow.Changed is the primary source, but WM_SIZE also covers
            // minimize/restore paths such as Win+D and the system menu.
            SyncMinimizedState();
        }
        else if (msgId == (uint)WindowMessage.WM_SETTINGCHANGE)
        {
            var changedSetting = Marshal.PtrToStringUni(e.Message.LParam);
            if (changedSetting == "Desktop")
            {
                if (LyricsWindowStatus.IsWallpaper && LyricsWindowStatus.IsLocked)
                {
                    _appUIThreadProvider.Execute(() =>
                    {
                        WorkerWHook.UnpinFromDesktop(this);
                        WorkerWHook.PinToDesktop(this);
                    });
                }
            }
        }
    }

    private void InitStatus()
    {
        SyncMinimizedState();
        OnIsShownInSwitchersChanged();
        OnIsAlwaysOnTopChanged();
        OnTitleBarAreaChanged();
        OnIsAdaptToEnvironmentChanged();

        if (LyricsWindowStatus.IsPinToTaskbar)
        {
            AppWindow.Changed += AppWindow_Changed;
            OnIsLockedChanged();
        }
        else if (LyricsWindowStatus.IsWallpaper)
        {
            AppWindow.Changed += AppWindow_Changed;
            OnIsLockedChanged();
        }
        else if (LyricsWindowStatus.IsWorkArea)
        {
            _windowManagerProvider.SetIsAppBar(this, true);
            LyricsWindowStatus.IsLocked = true;
            UpdateBackdropAccentColor();
            OnIsLockedChanged();
            AppWindow.Changed += AppWindow_Changed;
        }
        else
        {
            OnIsLockedChanged();
            AppWindow.Changed += AppWindow_Changed;
            if (LyricsWindowStatus.IsFullscreen)
            {
                this.SetWindowPresenter(AppWindowPresenterKind.FullScreen);
            }
            else if (LyricsWindowStatus.IsMaximized)
            {
                this.Maximize();
            }
        }

        // 先挪到屏幕外再显示，这样启动阶段不会在舞台上闪一下，但画布已经可见、Spout/NDI 有源。
        if (_parkOnStartup)
        {
            _parkOnStartup = false;
            TryParkForBackgroundOutput();
        }

        if (!Visible) Activate();

        _lyricsWindowVisibilityService.NotifyWindowLoaded(LyricsWindowStatus);
        UpdateNowPlayingBarStatus();
    }

    private void SyncMinimizedState()
    {
        var isMinimized = _windowManagerProvider.IsWindowMinimized(this);
        if (LyricsWindowStatus.IsMinimized != isMinimized)
        {
            LyricsWindowStatus.IsMinimized = isMinimized;
        }
    }

    public void UpdateBackdropAccentColor()
    {
        var oldValue = _backdropAccentColor;
        var newValue = ColorHelper.GetAccentColor(
            WindowNative.GetWindowHandle(this),
            LyricsWindowStatus.EnvironmentSampleMode);
        // 防止不必要刷新导致界面不流畅
        if (newValue != oldValue)
        {
            _backdropAccentColor = newValue;
            RequestUpdateAlbumArtThemeColors();
        }
    }

    private void RequestUpdateAlbumArtThemeColors()
    {
        _ = _albumArtThemeColorsDebounder.RunAsync(async () =>
        {
            var result = await _gsmtcService.CalculateAlbumArtThemeColorsAsync(LyricsWindowStatus, _backdropAccentColor);

            _appUIThreadProvider.Execute(() =>
            {
                NowPlayingPage.LyricsWindowStatus?.WindowPalette = result;
                RootGrid.RequestedTheme = result.ThemeType.ToElementTheme();
            });
        });
    }

    private void UpdateMonitorNameAndBounds()
    {
        var (name, rect) = _monitorProvider.GetMonitorInfoFromWindow(this);

        var currentMonitor = _monitorProvider.GetMonitors()
            .FirstOrDefault(m => string.Equals(m.GdiDeviceName, name, StringComparison.OrdinalIgnoreCase));

        var savedMonitor = _monitorProvider.ResolveMonitor(
            LyricsWindowStatus.MonitorDevicePath,
            LyricsWindowStatus.MonitorEdid,
            LyricsWindowStatus.MonitorDeviceName);

        // Prevent overwriting the saved monitor if it was just disconnected and the OS moved us.
        // The saved binding is kept so that it can be restored when the monitor comes back.
        if (savedMonitor is null &&
            (!string.IsNullOrEmpty(LyricsWindowStatus.MonitorDevicePath) ||
             !string.IsNullOrEmpty(LyricsWindowStatus.MonitorDeviceName)))
        {
            return;
        }

        LyricsWindowStatus.MonitorDeviceName = name;
        LyricsWindowStatus.MonitorBounds = rect;

        if (currentMonitor is not null)
        {
            if (!string.IsNullOrEmpty(currentMonitor.DevicePath))
                LyricsWindowStatus.MonitorDevicePath = currentMonitor.DevicePath;
            if (!string.IsNullOrEmpty(currentMonitor.EdidId))
                LyricsWindowStatus.MonitorEdid = currentMonitor.EdidId;
        }
    }

    // ====

    private void OnIsShownInSwitchersChanged()
    {
        _windowManagerProvider.SetIsShownInSwitchers(this, LyricsWindowStatus.IsShownInSwitchers);
    }

    private AppRect CalculatePlacement(AppRect currentWindowBounds, AppRect currentDisplayBounds, AppRect targetDisplayBounds, bool fitFullscreen)
    {
        if (fitFullscreen && IsNearlyEqual(currentWindowBounds, currentDisplayBounds, 3))
        {
            return targetDisplayBounds;
        }

        var relativeX = currentWindowBounds.Left - currentDisplayBounds.Left;
        var relativeY = currentWindowBounds.Top - currentDisplayBounds.Top;

        var width = Math.Min(currentWindowBounds.Width, targetDisplayBounds.Width);
        var height = Math.Min(currentWindowBounds.Height, targetDisplayBounds.Height);
        var left = targetDisplayBounds.Left + Math.Clamp(relativeX, 0, targetDisplayBounds.Width - width);
        var top = targetDisplayBounds.Top + Math.Clamp(relativeY, 0, targetDisplayBounds.Height - height);

        return new AppRect(left, top, width, height);
    }

    private bool IsNearlyEqual(AppRect rect1, AppRect rect2, double tolerance)
    {
        return Math.Abs(rect1.Left - rect2.Left) <= tolerance &&
               Math.Abs(rect1.Top - rect2.Top) <= tolerance &&
               Math.Abs(rect1.Right - rect2.Right) <= tolerance &&
               Math.Abs(rect1.Bottom - rect2.Bottom) <= tolerance;
    }

    private void OnIsAlwaysOnTopChanged()
    {
        _windowManagerProvider.SetIsAlwaysOnTop(this, LyricsWindowStatus.IsAlwaysOnTop);
        PinFillFontIcon.Opacity = LyricsWindowStatus.IsAlwaysOnTop ? 1 : 0;
        OnIsAlwaysOnTopPollingChanged();
    }

    private void OnIsAlwaysOnTopPollingChanged()
    {
        _alwaysOnTopPoller.Stop();
        LyricsWindowStatus.IsAlwaysOnTopPollingTimerRunning = false;

        if (LyricsWindowStatus.IsAlwaysOnTop && LyricsWindowStatus.IsAlwaysOnTopPolling)
        {
            _alwaysOnTopPoller.Start(async token =>
            {
                if (LyricsWindowStatus?.IsWallpaper != true)
                {
                    _appUIThreadProvider.Execute(() =>
                    {
                        _windowManagerProvider.SetIsAlwaysOnTop(this, true);
                    });
                }
            });
            LyricsWindowStatus.IsAlwaysOnTopPollingTimerRunning = true;
        }
    }

    private void OnIsLockedChanged()
    {
        if (LyricsWindowStatus.IsBorderlessWhenLocked)
        {
            _windowManagerProvider.SetIsBorderless(this, LyricsWindowStatus.IsLocked);
        }

        if (!LyricsWindowStatus.IsWallpaper)
        {
            _windowManagerProvider.SetIsBorderless(this, LyricsWindowStatus.IsLocked);
        }

        UnlockButton.Visibility = LyricsWindowStatus.IsAlwaysHideUnlockButton ? Visibility.Collapsed : Visibility.Visible;
        StopOverlayInputHelper();

        if (LyricsWindowStatus.IsLocked)
        {
            LockToggleButtonContainer.Visibility = Visibility.Visible;
            if (LyricsWindowStatus.IsWallpaper)
            {
                WorkerWHook.PinToDesktop(this);
            }
            else
            {
                if (LyricsWindowStatus.IsPinToTaskbar)
                {
                    PinToTaskbar();
                }

                if (!LyricsWindowStatus.IsAlwaysHideUnlockButton || LyricsWindowStatus.KeepNowPlayingBarInteractiveWhenLocked)
                {
                    StartOverlayInputHelper();
                }
                else
                {
                    _windowManagerProvider.SetIsClickThrough(this, true);
                }
            }
        }
        else
        {
            LockToggleButtonContainer.Visibility = Visibility.Collapsed;
            UnlockButton.Opacity = 0;
            _windowManagerProvider.SetIsClickThrough(this, false);
            if (LyricsWindowStatus.IsWallpaper)
            {
                WorkerWHook.UnpinFromDesktop(this);
            }
            else if (LyricsWindowStatus.IsPinToTaskbar)
            {
                _taskbarHook?.Dispose();
                _taskbarHook = null;
            }
        }
    }

    private void PinToTaskbar()
    {
        _taskbarHook?.Dispose();
        _taskbarHook = null;

        _taskbarHook = new TaskbarHook(this, LyricsWindowStatus.TaskbarPlacement, LyricsWindowStatus.MonitorBounds);
    }

    /// <summary>
    /// Reserves the docked work area again after the window has been shown.
    /// Hiding a docked window unregisters its AppBar, which restores the full
    /// desktop work area. Every show path must re-register the AppBar, otherwise
    /// Windows keeps the expanded work area and foreground windows no longer
    /// avoid the docked lyrics until the window is recreated.
    /// </summary>
    public void EnsureAppBarRegistered()
    {
        var status = LyricsWindowStatus;
        if (!status.IsWorkArea) return;

        _logger.LogDebug("Restoring the AppBar reservation of docked lyrics window \"{Name}\".", status.Name);
        _windowManagerProvider.SetIsAppBar(this, true);
        _windowManagerProvider.MoveAndResize(this, status.GetAppBarBounds());
    }

    public void ShowFromVisibilityPolicy()
    {
        // 已停靠（屏幕外）的窗口本来就在出帧，可见性策略不要把它挪回显示器。
        if (_parkedBounds != null) return;

        var status = LyricsWindowStatus;

        MoveToTargetMonitorIfNeeded();

        if (Visible && status.WindowState == LyricsWindowState.Opened) return;

        // OpenOrShowWindow also re-registers the AppBar of a docked window.
        _windowManagerProvider.OpenOrShowWindow<NowPlayingWindow>(status);

        if (status.IsLocked && !status.IsWallpaper &&
            (!status.IsAlwaysHideUnlockButton || status.KeepNowPlayingBarInteractiveWhenLocked))
        {
            RestartOverlayInputHelper();
        }
    }

    public void HideFromVisibilityPolicy(LyricsWindowHideReason reasons)
    {
        _windowManagerProvider.HideWindow(this, reasons);
        StopOverlayInputHelper();
    }

    private void MoveToTargetMonitorIfNeeded()
    {
        var status = LyricsWindowStatus;

        // Resolve the persisted identity (device path / EDID) to the GDI name that is valid for
        // the current topology. Fall back to the legacy GDI name for settings written by older
        // versions.
        var target = _monitorProvider.ResolveMonitor(
            status.MonitorDevicePath,
            status.MonitorEdid,
            status.MonitorDeviceName);

        if (target is null || string.IsNullOrEmpty(target.GdiDeviceName)) return;

        var targetMonitor = target.GdiDeviceName;

        var targetRect = _monitorProvider.GetMonitorRectFromDeviceName(targetMonitor);
        if (targetRect == AppRect.Empty) return;

        // MonitorFromWindow reports the nearest monitor even for a fully off-screen window, so
        // the monitor identity alone cannot prove the window is actually visible on the target.
        // Check the real window rect and reposition when it does not intersect the target.
        var windowRect = GetWindowBounds();
        if (windowRect.IntersectsWith(targetRect)) return;

        var currentMonitorInfo = _monitorProvider.GetMonitorInfoFromWindow(this);
        var newBounds = CalculatePlacement(windowRect, currentMonitorInfo.Item2, targetRect, true);
        status.WindowBounds = newBounds;
        _windowManagerProvider.MoveAndResize(this, newBounds);
    }

    private AppRect GetWindowBounds()
    {
        if (AppWindow is not { } appWindow) return LyricsWindowStatus.WindowBounds;

        var position = appWindow.Position;
        var size = appWindow.Size;
        return new AppRect(position.X, position.Y, size.Width, size.Height);
    }

    private void OnIsAdaptToEnvironmentChanged()
    {
        _underlayColorPoller.Stop();
        LyricsWindowStatus.IsUnderlayColorTimerRunning = false;

        if (LyricsWindowStatus.IsAdaptToEnvironment)
        {
            _underlayColorPoller.Start(async token =>
            {
                _appUIThreadProvider.Execute(() =>
                {
                    UpdateBackdropAccentColor();
                });
            });
            LyricsWindowStatus.IsUnderlayColorTimerRunning = true;
        }
        else
        {
            _backdropAccentColor = Colors.Transparent;
            RequestUpdateAlbumArtThemeColors();
        }
    }

    private void OnWorkAreaChanged()
    {
        // Do not call UpdateMonitorNameAndBounds() here: the user just picked a monitor in the
        // settings UI, and the window is still on the old monitor. Overwriting the binding with
        // the current window position would undo the selection.
        if (LyricsWindowStatus.IsWorkArea)
        {
            var target = _monitorProvider.ResolveMonitor(
                LyricsWindowStatus.MonitorDevicePath,
                LyricsWindowStatus.MonitorEdid,
                LyricsWindowStatus.MonitorDeviceName);

            if (target is not null && !string.IsNullOrEmpty(target.GdiDeviceName))
            {
                LyricsWindowStatus.MonitorBounds =
                    _monitorProvider.GetMonitorRectFromDeviceName(target.GdiDeviceName);
            }

            _windowManagerProvider.UpdateAppBar(this);
            LyricsWindowStatus.IsLocked = true;
        }
    }

    private void OnTitleBarAreaChanged()
    {
        SetTitleBarArea(LyricsWindowStatus.TitleBarArea);
    }

    // ====

    public void SetTitleBarArea(TitleBarArea titleBarArea)
    {
        if (AppWindow == null) return;

        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;

        switch (titleBarArea)
        {
            case TitleBarArea.None:
                AppWindow.TitleBar.SetDragRectangles([new RectInt32(0, 0, 0, 0)]);
                break;

            case TitleBarArea.Top:
                AppWindow.TitleBar.SetDragRectangles([
                    new RectInt32(
                        0,
                        0,
                        (int)(TopCommandGrid.ActualWidth * scale),
                        (int)(TopCommandGrid.ActualHeight * scale)
                    )
                ]);
                break;

            case TitleBarArea.Whole:
                AppWindow.TitleBar.SetDragRectangles([
                    new RectInt32(
                        0,
                        0,
                        (int)(RootGrid.ActualWidth * scale),
                        (int)(RootGrid.ActualHeight * scale)
                    )
                ]);
                break;
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (UiTestSession.IsEnabled)
        {
            if (_settingsService.AppSettings.GeneralSettings.ExitOnLyricsWindowClosed)
            {
                _windowManagerProvider.ExitApp();
            }

            return;
        }

        var exitOnClose = _settingsService.AppSettings.GeneralSettings.ExitOnLyricsWindowClosed;

        if (!LyricsWindowStatus.IsClosingProgrammatically && !exitOnClose)
        {
            // 记住这次“用户手动关闭”：下次启动不再把这个窗口投到屏幕上，
            // 直到用户自己把它打开一次（OpenOrShowWindow 会把意愿改回“开”）。
            // 立即落盘，避免关机/杀进程时丢掉最后一次操作。
            LyricsWindowStatus.IsProjectionEnabled = false;
            if (!LyricsWindowStatus.IsAutoOpenSuppressed)
            {
                LyricsWindowStatus.IsAutoOpenSuppressed = true;
                _logger.LogInformation(
                    "Lyrics window \"{Name}\" closed by user; projection disabled and saved.",
                    LyricsWindowStatus.Name);
            }
            _settingsService.TryWriteImmediately();

            // 用户主动关闭且该窗口正在承担 Spout/NDI 输出时，不销毁窗口，改为停靠到屏幕外继续出帧。
            // 否则画布 Unloaded 会关闭输出源，NDI/Spout 直接断流（隐藏/最小化同样会停止渲染）。
            if (TryParkForBackgroundOutput())
            {
                args.Cancel = true;
                return;
            }
        }

        if (exitOnClose)
        {
            _windowManagerProvider.ExitApp();
        }
    }

    /// <summary>
    /// 该窗口是否正在对外输出（Spout / NDI）。
    /// </summary>
    private bool IsUsedForExternalOutput =>
        LyricsWindowStatus.IsSpoutOutputEnabled || LyricsWindowStatus.IsNdiOutputEnabled;

    /// <summary>
    /// 窗口是否处于“为保持输出而停靠在屏幕外”的状态。
    /// </summary>
    public bool IsParkedForOutput => _parkedBounds != null;

    /// <summary>
    /// 关闭窗口时保留外部输出：把窗口整体挪到屏幕外（保持 Visible），画布继续出帧，
    /// Spout / NDI 保持有源。返回 true 表示已停靠，调用方应取消这次关闭。
    /// </summary>
    private bool TryParkForBackgroundOutput()
    {
        if (_parkedBounds != null) return true;
        if (!IsUsedForExternalOutput) return false;

        // 壁纸模式与停靠（任务栏）模式依赖窗口贴在桌面/工作区上，不参与停靠。
        if (LyricsWindowStatus.IsWallpaper || LyricsWindowStatus.IsWorkArea) return false;

        if (AppWindow is not { } appWindow) return false;

        // 真全屏时先退回窗口态，否则 MoveAndResize 可能失败。
        _parkedWasFullScreen = appWindow.Presenter?.Kind == AppWindowPresenterKind.FullScreen;
        _parking = true;
        try
        {
            if (_parkedWasFullScreen)
            {
                appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            }

            var position = appWindow.Position;
            var size = appWindow.Size;

            // 启动即停靠时窗口可能还没完成首次布局，尺寸还是 0，退回配置里的尺寸。
            var width = size.Width >= 2 ? size.Width : (int)Math.Max(LyricsWindowStatus.WindowBounds.Width, 1);
            var height = size.Height >= 2 ? size.Height : (int)Math.Max(LyricsWindowStatus.WindowBounds.Height, 1);

            // 退出全屏后窗口会带上边框，客户区比外框小；补上差值，保证 NDI/Spout 输出分辨率不变。
            var client = appWindow.ClientSize;
            var extraWidth = Math.Max(size.Width - client.Width, 0);
            var extraHeight = Math.Max(size.Height - client.Height, 0);

            _parkedBounds = new AppRect(position.X, position.Y, width, height);

            appWindow.MoveAndResize(new RectInt32(ParkedOffsetX, 0, width + extraWidth, height + extraHeight));

            // 不要置 IsUserHidden：LyricsWindowVisibilityService 会把它当成“用户隐藏”，
            // 立刻调用 Hide()，窗口一旦隐藏 Win2D 就停止出帧，Spout/NDI 随之中断。

            _logger.LogInformation(
                "Parked lyrics window \"{Name}\" off-screen to keep Spout/NDI output alive.",
                LyricsWindowStatus.Name);
            return true;
        }
        catch (Exception ex)
        {
            _parkedBounds = null;
            _logger.LogWarning(ex, "Failed to park lyrics window \"{Name}\"; closing normally.",
                LyricsWindowStatus.Name);
            return false;
        }
        finally
        {
            _parking = false;
        }
    }

    /// <summary>
    /// 把停靠在屏幕外的窗口恢复到用户原来的位置。
    /// </summary>
    public void RestoreFromOutputPark()
    {
        if (_parkedBounds is not { } bounds) return;
        if (AppWindow is not { } appWindow) return;

        _parkedBounds = null;
        _windowManagerProvider.MoveAndResize(this, bounds);

        if (_parkedWasFullScreen)
        {
            _parkedWasFullScreen = false;
            appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }

        _logger.LogInformation("Restored parked lyrics window \"{Name}\".", LyricsWindowStatus.Name);
    }

    /// <summary>
    /// 窗口被销毁时，如果它还在承担 Spout/NDI 输出，就延迟一点把它以「停靠」方式重新建出来。
    /// 这样输出源永远不依赖用户是否点过关闭、也不依赖任何关闭路径的实现细节。
    /// </summary>
    private void ScheduleOutputGuard()
    {
        // 只保默认窗口：切换窗口模式时旧窗口被程序化关闭属于正常行为，不必强行重建。
        if (!IsUsedForExternalOutput || !LyricsWindowStatus.IsDefault) return;

        var status = LyricsWindowStatus;

        // 防止“重建 → 又被关掉 → 再重建”的空转。
        var now = DateTime.UtcNow;
        if (OutputGuardTimes.TryGetValue(status.Name, out var last) && (now - last).TotalSeconds < 10) return;
        OutputGuardTimes[status.Name] = now;

        _ = Task.Delay(1200).ContinueWith(_ =>
        {
            if (!(status.IsSpoutOutputEnabled || status.IsNdiOutputEnabled)) return;

            _appUIThreadProvider.Execute(() =>
            {
                if (!(status.IsSpoutOutputEnabled || status.IsNdiOutputEnabled)) return;
                if (_windowManagerProvider.GetNowPlayingWindow(status) != null) return;

                _logger.LogInformation(
                    "Lyrics window \"{Name}\" was closed while Spout/NDI output is enabled; recreating it parked.",
                    status.Name);

                _windowManagerProvider.OpenOrShowWindow<NowPlayingWindow>(status, parkOnStartup: true);
            });
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 用户在「显示器布局」里关闭投屏：只把窗口从舞台上撤下来，不销毁窗口、不改用户隐藏状态。
    /// 开着 Spout/NDI 时窗口停靠到屏幕外继续出帧；没有任何输出时才允许真正关闭。
    /// 返回 true 表示窗口已停靠、仍然存在（调用方不要再走关闭流程）。
    /// </summary>
    public bool HideFromProjection()
    {
        // 用户关掉投屏：这是要记住的意愿，立即落盘，下次开机就保持“不上屏”。
        LyricsWindowStatus.IsProjectionEnabled = false;
        LyricsWindowStatus.IsAutoOpenSuppressed = true;
        _settingsService.TryWriteImmediately();

        var parked = TryParkForBackgroundOutput();

        if (!parked)
        {
            _logger.LogInformation(
                "Lyrics window \"{Name}\" projection disabled; window will be closed.",
                LyricsWindowStatus.Name);
        }

        return parked;
    }

    private void LyricsWindowStatus_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(LyricsWindowStatus.IsSpoutOutputEnabled) or
            nameof(LyricsWindowStatus.IsNdiOutputEnabled)))
            return;

        // 只处理“停靠中且输出已全部关闭”的情况：此时窗口唯一的用途就是出帧，留着没有意义。
        if (_parkedBounds == null || IsUsedForExternalOutput) return;

        // 开关是在这个窗口的设置页里点的，直接关窗会打断那次属性写入，排到下一轮消息里再关。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_parkedBounds == null || IsUsedForExternalOutput) return;

            _logger.LogInformation(
                "Spout/NDI output disabled for parked window \"{Name}\"; closing it.",
                LyricsWindowStatus.Name);

            _windowManagerProvider.CloseWindow(this);
        });
    }

    protected override void OnClosed()
    {
        // 兜底：只要 Spout/NDI 还开着，这个窗口就不该消失。
        // 任何路径（程序化关闭、切换模式、外部命令）真把它销毁了，就在这里静默重建一个停靠窗口，保证信号源持续可抓。
        ScheduleOutputGuard();

        StopOverlayInputHelper();

        DetachXamlEventHandlers();

        RootGrid.XamlRoot?.Changed -= XamlRoot_Changed;

        AppWindow?.Changed -= AppWindow_Changed;
        AppWindow?.Closing -= AppWindow_Closing;
        LyricsWindowStatus.PropertyChanged -= LyricsWindowStatus_PropertyChanged;
        LyricsWindowStatus.IsClosingProgrammatically = false;

        _wmm?.WindowMessageReceived -= Wmm_WindowMessageReceived;
        _wmm?.Dispose();
        _wmm = null;

        _alwaysOnTopPoller.Stop();
        _alwaysOnTopPoller.Dispose();
        LyricsWindowStatus.IsAlwaysOnTopPollingTimerRunning = false;

        _underlayColorPoller.Stop();
        _underlayColorPoller.Dispose();
        LyricsWindowStatus.IsUnderlayColorTimerRunning = false;

        _albumArtThemeColorsDebounder.Dispose();

        _taskbarHook?.Dispose();
        _taskbarHook = null;
    }

    /// <summary>
    /// A must call method to detach all XAML event handlers to prevent memory leaks.
    /// </summary>
    private void DetachXamlEventHandlers()
    {
        RootGrid.Loaded -= RootGrid_Loaded;
        RootGrid.SizeChanged -= RootGrid_SizeChanged;

        TopCommandGrid.PointerEntered -= TopCommandGrid_PointerEntered;
        TopCommandGrid.PointerExited -= TopCommandGrid_PointerExited;

        MusicGalleryButton.Click -= MusicGalleryButton_Click;
        SettingsWindowButton.Click -= SettingsWindowButton_Click;
        LyricsWindowSwitchButton.Click -= LyricsWindowSwitchButton_Click;

        LockButton.Click -= LockButton_Click;
        AOTButton.Click -= AOTButton_Click;
        FullscreenButton.Click -= FullscreenButton_Click;
        MinimizeButton.Click -= MinimizeButton_Click;
        MaximizeButton.Click -= MaximizeButton_Click;
        CloseButton.Click -= CloseButton_Click;

        UnlockButton.Click -= UnlockButton_Click;
        UnlockButton.PointerEntered -= UnlockButton_PointerEntered;
        UnlockButton.PointerExited -= UnlockButton_PointerExited;
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
        {
            SyncMinimizedState();

            if (AppWindow == null) return;

            var presenter = AppWindow.Presenter;

            //Debug.WriteLine(
            //    "AppWindow changed: " +
            //    "PositionChanged={0}, " +
            //    "SizeChanged={1}, " +
            //    "PresenterChanged={2}, " +
            //    "CurrentPresenter={3}, PresenterType={4}",
            //    args.DidPositionChange, args.DidSizeChange, args.DidPresenterChange, presenter?.GetType().Name, presenter?.Kind.ToString());

            if (presenter?.Kind == AppWindowPresenterKind.Overlapped)
            {
                if (presenter is OverlappedPresenter overlappedPresenter)
                {
                    if (overlappedPresenter.State == OverlappedPresenterState.Restored)
                    {
                        EnterMaximizeFontIcon.Opacity = 1;
                        ExitMaximizeFontIcon.Opacity = 0;
                        LyricsWindowStatus.IsMaximized = false;
                    }
                    else if (overlappedPresenter.State == OverlappedPresenterState.Maximized)
                    {
                        EnterMaximizeFontIcon.Opacity = 0;
                        ExitMaximizeFontIcon.Opacity = 1;
                        LyricsWindowStatus.IsMaximized = true;
                    }

                    EnterFullscreenFontIcon.Opacity = 1;
                    ExitFullscreenFontIcon.Opacity = 0;
                    MaximizeButton.Visibility = Visibility.Visible;
                    AOTButton.Visibility = Visibility.Visible;
                    MinimizeButton.Visibility = Visibility.Visible;
                    LockButton.Visibility = Visibility.Visible;

                    // 停靠到屏幕外只是为了能移动窗口退出全屏，别把“全屏”这个用户设置改掉。
                    if (!_parking && _parkedBounds == null) LyricsWindowStatus.IsFullscreen = false;
                }
            }
            else if (presenter?.Kind == AppWindowPresenterKind.FullScreen)
            {
                EnterMaximizeFontIcon.Opacity = 0;
                ExitMaximizeFontIcon.Opacity = 0;

                EnterFullscreenFontIcon.Opacity = 0;
                ExitFullscreenFontIcon.Opacity = 1;
                MaximizeButton.Visibility = Visibility.Collapsed;
                AOTButton.Visibility = Visibility.Collapsed;
                MinimizeButton.Visibility = Visibility.Collapsed;
                LockButton.Visibility = Visibility.Collapsed;

                LyricsWindowStatus.IsMaximized = false;
                LyricsWindowStatus.IsFullscreen = true;
            }

            if (args.DidPositionChange || args.DidSizeChange)
            {
                var size = AppWindow.Size;
                var rect = AppWindow.Position;

                if (rect.X < 0 && rect.Y < 0 && rect.X + size.Width < 0 && rect.Y + size.Height < 0)
                {
                }
                // 仅非壁纸模式才忽略最大化全屏化
                // 壁纸模式将记忆最大化全屏化之后的坐标以便正确固定到桌面
                else if (!LyricsWindowStatus.IsWallpaper &&
                         (LyricsWindowStatus.IsMaximized || LyricsWindowStatus.IsFullscreen))
                {
                }
                // 忽略壁纸模式+已锁定状态防止在固定到桌面的过程中由于坐标系变换导致的错误的坐标被记忆
                else if (LyricsWindowStatus.IsWallpaper && LyricsWindowStatus.IsLocked)
                {
                }
                // 停靠到屏幕外是为了保持输出，不要把那个坐标记进布局设置
                else if (_parkedBounds != null)
                {
                }
                else
                {
                    _ = _windowBoundsChangeDebouncer.RunAsync(() =>
                    {
                        LyricsWindowStatus.WindowBounds = new AppRect(rect.X, rect.Y, size.Width, size.Height);
                        UpdateMonitorNameAndBounds();
                    });
                }
            }
        }
    }

    private void TopCommandGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        TopCommandGrid.Opacity = 1f;
    }

    private void TopCommandGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        TopCommandGrid.Opacity = 0f;
    }

    private void MusicGalleryButton_Click(object sender, RoutedEventArgs e)
    {
        _windowManagerProvider.OpenOrShowWindow<MusicGalleryWindow>();
    }

    private async void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!UiTestSession.IsEnabled && _settingsService.AppSettings.GeneralSettings.ExitOnLyricsWindowClosed)
        {
            _windowManagerProvider.ExitApp();
        }
        else if (!UiTestSession.IsEnabled && TryParkForBackgroundOutput())
        {
            // 直接停靠：不要先 Hide 再投递 WM_CLOSE，否则中间会中断出帧。
            TopCommandFlyout.Hide();
        }
        else
        {
            // 实测：任务栏缩略图关闭（指针在窗口外）、指针在窗口内但未点击按钮时 Alt+F4、
            // 点击按钮后移出窗口再从任务栏关闭，均可正常回收；唯独"点击顶栏关闭按钮、指针仍停在按钮上"时无法回收。
            // 因此先隐藏窗口，让 XAML 收到指针离开并复位按钮的 PointerOver/Pressed 状态，
            // 再投递 WM_CLOSE，与任务栏缩略图关闭走完全相同的路径（AppWindow.Closing -> PrepareWindowClosing）。
            TopCommandFlyout.Hide();
            AppWindow?.Hide();

            await Task.Delay(200);

            User32.PostMessage(WindowNative.GetWindowHandle(this), (uint)WindowMessage.WM_CLOSE);
        }
    }

    private void LyricsWindowSwitchButton_Click(object sender, RoutedEventArgs e)
    {
        _windowManagerProvider.OpenOrShowWindow<LyricsWindowSwitchWindow>();
    }

    private void SettingsWindowButton_Click(object sender, RoutedEventArgs e)
    {
        _windowManagerProvider.OpenOrShowWindow<SettingsWindow>();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        _windowManagerProvider.MinimizeWindow(this);
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateNowPlayingBarStatus();
        UpdateTopCommandGridStatus();
        OnTitleBarAreaChanged();
    }

    private void UpdateNowPlayingBarStatus()
    {
        var bar = NowPlayingPage.PlaybackControlBar;
        bar?.UpdateStatus();
    }

    private void UpdateTopCommandGridStatus()
    {
        if (RootGrid.ActualWidth < 400 || RootGrid.ActualHeight <= 64)
        {
            TopCenterCommandGrid.Visibility = Visibility.Visible;
            if (TopCommandGrid.Children.Contains(TopLeftCommandGrid))
                TopCommandGrid.Children.Remove(TopLeftCommandGrid);

            if (TopCommandGrid.Children.Contains(TopRightCommandGrid))
                TopCommandGrid.Children.Remove(TopRightCommandGrid);

            if (!TopCommandFlyoutContainer.Children.Contains(TopLeftCommandGrid))
                TopCommandFlyoutContainer.Children.Add(TopLeftCommandGrid);

            if (!TopCommandFlyoutContainer.Children.Contains(TopRightCommandGrid))
                TopCommandFlyoutContainer.Children.Add(TopRightCommandGrid);
        }
        else
        {
            TopCenterCommandGrid.Visibility = Visibility.Collapsed;
            TopCommandFlyoutContainer.Children.Clear();
            if (!TopCommandGrid.Children.Contains(TopLeftCommandGrid)) TopCommandGrid.Children.Add(TopLeftCommandGrid);

            if (!TopCommandGrid.Children.Contains(TopRightCommandGrid))
                TopCommandGrid.Children.Add(TopRightCommandGrid);
        }
    }


    private void StartOverlayInputHelper()
    {
        if (_overlayInputHelper != null) return;

        _overlayInputHelper = new OverlayInputHelper(this);
        _overlayInputHelper.Register(RootGrid);
        _overlayInputHelper.Register(LockToggleButtonContainer);
        var bar = NowPlayingPage.PlaybackControlBar;
        if (LyricsWindowStatus.KeepNowPlayingBarInteractiveWhenLocked && bar != null) _overlayInputHelper.Register(bar);

        _overlayInputHelper.OnInteractiveAreaMoved = args =>
        {
            if (args.Elements.Contains(LockToggleButtonContainer) || (bar != null && args.Elements.Contains(bar)))
            {
                _windowManagerProvider.SetIsClickThrough(this, false);
            }
            else
            {
                UnlockButton.Opacity = 1;
                _windowManagerProvider.SetIsClickThrough(this, true);
            }
        };
        _overlayInputHelper.OnInteractiveAreaExited = () =>
        {
            UnlockButton.Opacity = 0;
            _windowManagerProvider.SetIsClickThrough(this, true);
        };
        _overlayInputHelper.Start();
        LyricsWindowStatus.IsOverlayInputHelperRunning = true;
    }

    public void StopOverlayInputHelper()
    {
        _overlayInputHelper?.Stop();
        _overlayInputHelper = null;
        LyricsWindowStatus.IsOverlayInputHelperRunning = false;
    }

    public void RestartOverlayInputHelper()
    {
        StopOverlayInputHelper();
        StartOverlayInputHelper();
    }

    private void UnlockButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (LyricsWindowStatus.IsLocked) UnlockButton.Opacity = 1;
    }

    private void UnlockButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (LyricsWindowStatus.IsLocked) UnlockButton.Opacity = 0;
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        LyricsWindowStatus.IsLocked = false;
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        LyricsWindowStatus.IsLocked = true;
    }

    private void AOTButton_Click(object sender, RoutedEventArgs e)
    {
        LyricsWindowStatus.IsAlwaysOnTop = !LyricsWindowStatus.IsAlwaysOnTop;
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        if (EnterFullscreenFontIcon.Opacity == 1)
            this.SetWindowPresenter(AppWindowPresenterKind.FullScreen);
        else if (ExitFullscreenFontIcon.Opacity == 1) this.SetWindowPresenter(AppWindowPresenterKind.Overlapped);
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (EnterMaximizeFontIcon.Opacity == 1)
            this.Maximize();
        else if (ExitMaximizeFontIcon.Opacity == 1) this.Restore();
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        InitStatus();
        RootGrid.XamlRoot?.Changed += XamlRoot_Changed;
        OnTitleBarAreaChanged();
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        OnTitleBarAreaChanged();
    }

    public void Receive(LyricsStyleColorConfigChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus.LyricsStyleSettings)
            RequestUpdateAlbumArtThemeColors();
    }

    public void Receive(LyricsBackgroundColorConfigChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus.LyricsBackgroundSettings)
            RequestUpdateAlbumArtThemeColors();
    }

    public void Receive(LyricsWindowPaletteConfigChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            RequestUpdateAlbumArtThemeColors();
    }

    public void Receive(LyricsWindowAdaptToEnvironmentChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
        {
            OnIsAdaptToEnvironmentChanged();
            RequestUpdateAlbumArtThemeColors();
        }
    }

    public void Receive(CurrentIsPlayingChangedMessage message)
    {
        _taskbarThumbnailProvider.UpdatePlayPauseState(WindowNative.GetWindowHandle(this), _gsmtcService.CurrentIsPlaying);
    }

    public void Receive(LyricsWindowShownInSwitchersChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            OnIsShownInSwitchersChanged();
    }

    public void Receive(LyricsWindowAlwaysOnTopChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            OnIsAlwaysOnTopChanged();
    }

    public void Receive(LyricsWindowAlwaysOnTopPollingChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            OnIsAlwaysOnTopPollingChanged();
    }

    public void Receive(LyricsWindowLockConfigChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            OnIsLockedChanged();
    }

    public void Receive(LyricsWindowPlayingBarConfigChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            UpdateNowPlayingBarStatus();
    }

    public void Receive(AlbumArtBytesChangedMessage message)
    {
        RequestUpdateAlbumArtThemeColors();
    }

    public void Receive(LyricsWindowWorkAreaConfigChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            OnWorkAreaChanged();
    }

    public void Receive(LyricsWindowNameChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            Title = $"{LyricsWindowStatus.Name} - {Core.Constants.App.AppName}";
    }

    public void Receive(LyricsWindowTaskbarPlacementChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            _taskbarHook?.UpdatePlacement(LyricsWindowStatus.TaskbarPlacement);
    }

    public void Receive(LyricsWindowTitleBarAreaChangedMessage message)
    {
        if (message.Sender == LyricsWindowStatus)
            OnTitleBarAreaChanged();
    }
    }
