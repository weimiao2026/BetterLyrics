using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.Sdk.Interfaces.Plugins;
using BetterLyrics.WinUI3.UITest;
using BetterLyrics.WinUI3.Views;
using CommunityToolkit.Mvvm.DependencyInjection;
using LiteDB;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx;
using UnhandledExceptionEventArgs = Microsoft.UI.Xaml.UnhandledExceptionEventArgs;

namespace BetterLyrics.WinUI3;

public partial class App : Application
{
    private readonly ILogger<App> _logger;
    private SimpleSplashScreen? _splashScreen;
    private Window? m_window;

    public App()
    {
        InitializeComponent();

        ATL.Settings.NullAbsentValues = true;
        BsonMapper.Global.EmptyStringToNull = false;

        _logger = Ioc.Default.GetRequiredService<ILogger<App>>();

        _logger.LogInformation("App started");

        try
        {
            var xamlAssemblyPath = typeof(Microsoft.UI.Xaml.Application).Assembly.Location;
            _logger.LogInformation("WinUI runtime: {FileVersion} ({Path})",
                System.Diagnostics.FileVersionInfo.GetVersionInfo(xamlAssemblyPath).FileVersion,
                xamlAssemblyPath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to log the WinUI runtime version.");
        }

        // 注册全局异常捕获
        UnhandledException += App_UnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        AppDomain.CurrentDomain.FirstChanceException += CurrentDomain_FirstChanceException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
    }

    public new static App Current => (App)Application.Current;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // 应用增强动效/全局字体设置项
            var settingsService = Ioc.Default.GetRequiredService<ISettingsService>();
            _logger.LogDebug("Applying global appearance settings. Animations: {Animations}; font: {FontFamily}.",
                settingsService.AppSettings.GeneralSettings.EnhanceControlInteractiveAnimations,
                settingsService.AppSettings.GeneralSettings.GlobalFontFamily);
            UpdateGlobalStyles(settingsService.AppSettings.GeneralSettings.EnhanceControlInteractiveAnimations);
            UpdateGlobalFontFamily(settingsService.AppSettings.GeneralSettings.GlobalFontFamily);

            var windowManagerProvider = Ioc.Default.GetRequiredService<IWindowManagerProvider>();
            var appUiThreadProvider = Ioc.Default.GetRequiredService<IAppUIThreadProvider>();

            // 初始化 IAppUIThreadProvider
            m_window = windowManagerProvider.OpenOrShowWindow<SystemTrayWindow>();
            appUiThreadProvider.Initialize(m_window.DispatcherQueue);

            if (!UiTestSession.IsEnabled && settingsService.AppSettings.GeneralSettings.ShowSplashScreen)
            {
                _splashScreen = SimpleSplashScreen.ShowDefaultSplashScreen();
            }

            var globalToastProvider = Ioc.Default.GetRequiredService<IGlobalToastProvider>();
            globalToastProvider.Initialize();

            // 初始化 IScreenKeeperService
            _ = Ioc.Default.GetRequiredService<IScreenKeeperService>();

            // 初始化 IMonitorBindingService：把旧版保存的 \\.\DISPLAYn 迁移为稳定的显示器 device path
            _ = Ioc.Default.GetRequiredService<IMonitorBindingService>();

            _ = LaunchAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "OnLaunched: ");
            System.Windows.Forms.MessageBox.Show(ex.Message, "OnLaunched: Fatal error", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
            Environment.Exit(1);
        }
    }

    private async Task LaunchAsync()
    {
        try
        {
            await InitAppServicesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LaunchAsync: ");
            System.Windows.Forms.MessageBox.Show(ex.Message, "LaunchAsync: Fatal error", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
            Environment.Exit(1);
        }
        finally
        {
            _splashScreen?.Dispose();
            HandleNormalLaunch();
        }
    }

    private void HandleNormalLaunch()
    {
        try
        {
            if (UiTestSession.IsEnabled)
            {
                _ = WindowGcTestRunner.RunAsync();
                return;
            }

            var settingsService = Ioc.Default.GetRequiredService<ISettingsService>();
            var windowManagerProvider = Ioc.Default.GetRequiredService<IWindowManagerProvider>();
            var wallpaperEngineService = Ioc.Default.GetRequiredService<IWallpaperEngineService>();
            var monitorProvider = Ioc.Default.GetRequiredService<IMonitorProvider>();
            var activeWallpaperProjectPaths = wallpaperEngineService.GetActiveWallpaperProjectPaths();

            // 初始化歌词切换窗口
            _ = windowManagerProvider.OpenOrShowWindow<LyricsWindowSwitchWindow>();

            // 自动打开歌词窗口逻辑
            {
                var autoStartLyricsWindow = settingsService.AppSettings.GeneralSettings.AutoStartLyricsWindow;

                // 启动决策只看「投屏开关」的持久状态 IsProjectionEnabled：
                //   · 上次是开 → 正常投到目标显示器；
                //   · 上次是关 → 只在承担 Spout/NDI 输出时静默建窗并停靠到屏幕外，保住信号源。
                // 停靠动作本身不改写这个状态，否则两次开机就会在“开/关”之间来回翻转。
                var defaultStatus = settingsService.AppSettings.WindowBoundsRecords
                    .Where(x => x.IsDefault);
                if (defaultStatus != null)
                {
                    foreach (var item in defaultStatus)
                    {
                        var wantsOutput = item.IsSpoutOutputEnabled || item.IsNdiOutputEnabled;
                        var wantsProjection = item.IsProjectionEnabled && autoStartLyricsWindow;

                        // 既不上屏、也不需要对外输出：不建窗口。
                        if (!wantsProjection && !wantsOutput) continue;
                        // 已绑定其他壁纸的窗口由 Wallpaper Engine 联动服务决定是否显示
                        if (IsBoundToInactiveWallpaper(item, activeWallpaperProjectPaths)) continue;

                        var monitorReady =
                            (string.IsNullOrEmpty(item.MonitorDeviceName) &&
                             string.IsNullOrEmpty(item.MonitorDevicePath)) ||
                            monitorProvider.IsMonitorConnected(item.MonitorDevicePath, item.MonitorEdid,
                                item.MonitorDeviceName);

                        // 屏幕没就绪时不再直接放弃：先把窗口建出来（不占屏幕、照样出帧），
                        // 再接一个后台等待，等外接屏枚举完成后自动把它投上去。
                        windowManagerProvider.OpenOrShowWindow<NowPlayingWindow>(item,
                            parkOnStartup: !wantsProjection || !monitorReady);

                        if (wantsProjection && !monitorReady)
                        {
                            _logger.LogInformation(
                                "Bound monitor of lyrics window \"{Name}\" is not ready yet; window parked, projection will follow.",
                                item.Name);
                            ScheduleProjectionWhenMonitorReady(item, monitorProvider, windowManagerProvider);
                        }
                        else if (wantsProjection)
                        {
                            _logger.LogInformation(
                                "Restored lyrics window \"{Name}\" from last projection state (enabled).",
                                item.Name);
                        }
                        else
                        {
                            _logger.LogInformation(
                                "Lyrics window \"{Name}\" stayed off-screen: projection is disabled (keeping Spout/NDI alive).",
                                item.Name);
                        }

                        if (!settingsService.AppSettings.GeneralSettings.MultiNowPlayingWindowMode)
                        {
                            break;
                        }
                    }
                }
            }

            // 根据当前 Wallpaper Engine 壁纸同步已绑定窗口
            Ioc.Default.GetRequiredService<IWallpaperEngineLyricsWindowService>().Initialize();

            // 自动打开音乐库逻辑
            if (settingsService.AppSettings.MusicGallerySettings.AutoOpen)
            {
                windowManagerProvider.OpenOrShowWindow<MusicGalleryWindow>();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HandleNormalLaunch: ");
            System.Windows.Forms.MessageBox.Show(ex.Message, "HandleNormalLaunch: Fatal error", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
            Environment.Exit(1);
        }
    }

    /// <summary>
    /// 开机时外接屏常常比应用晚几秒才枚举完成。这里轮询等待它出现，
    /// 一旦就绪就把已停靠的歌词窗口投回目标显示器；用户期间改过投屏开关则立即放弃。
    /// </summary>
    private static void ScheduleProjectionWhenMonitorReady(LyricsWindowStatus status,
        IMonitorProvider monitorProvider, IWindowManagerProvider windowManagerProvider)
    {
        var logger = Ioc.Default.GetRequiredService<ILogger<App>>();
        var uiThreadProvider = Ioc.Default.GetRequiredService<IAppUIThreadProvider>();

        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 120; attempt++)
            {
                await Task.Delay(1000);

                if (!status.IsProjectionEnabled) return;

                var ready = (string.IsNullOrEmpty(status.MonitorDeviceName) &&
                             string.IsNullOrEmpty(status.MonitorDevicePath)) ||
                            monitorProvider.IsMonitorConnected(status.MonitorDevicePath, status.MonitorEdid,
                                status.MonitorDeviceName);
                if (!ready) continue;

                uiThreadProvider.Execute(() =>
                {
                    if (!status.IsProjectionEnabled) return;

                    var window = windowManagerProvider.GetNowPlayingWindow(status);
                    if (window is NowPlayingWindow nowPlayingWindow)
                    {
                        nowPlayingWindow.RestoreFromOutputPark();
                        logger.LogInformation(
                            "Bound monitor of lyrics window \"{Name}\" is ready; projection restored.",
                            status.Name);
                    }
                    else
                    {
                        windowManagerProvider.OpenOrShowWindow<NowPlayingWindow>(status);
                        logger.LogInformation(
                            "Bound monitor of lyrics window \"{Name}\" is ready; window created for projection.",
                            status.Name);
                    }
                });
                return;
            }

            logger.LogWarning(
                "Bound monitor of lyrics window \"{Name}\" never appeared; window stays parked.",
                status.Name);
        });
    }

    private static bool IsBoundToInactiveWallpaper(LyricsWindowStatus status,
        IReadOnlySet<string>? activeWallpaperProjectPaths)
    {
        if (activeWallpaperProjectPaths == null || string.IsNullOrWhiteSpace(status.WallpaperEngineBindingPath))
        {
            return false;
        }

        var bindingPath = status.WallpaperEngineBindingPath.Replace('/', '\\');
        return !activeWallpaperProjectPaths.Contains(bindingPath);
    }

    private static async Task InitAppServicesAsync()
    {
        var settingsService = Ioc.Default.GetRequiredService<ISettingsService>();

        // 迁移逻辑
        var migrationService = Ioc.Default.GetRequiredService<IDatabaseMigrationService>();
        await migrationService.MigrateAllAsync();

        var songSearchMapService = Ioc.Default.GetRequiredService<ISongSearchMapService>();
        var obsoleteSongSearchMap = settingsService.AppSettings.MappedSongSearchQueries;
        if (obsoleteSongSearchMap.Count > 0)
        {
            foreach (var item in obsoleteSongSearchMap)
            {
                await songSearchMapService.SaveMappingAsync(item);
            }

            obsoleteSongSearchMap.Clear();
        }

        // 启动后台扫描
        var fileSystemService = Ioc.Default.GetRequiredService<IFileSystemService>();
        foreach (var item in settingsService.AppSettings.LocalMediaFolders)
        {
            _ = Task.Run(async () => await fileSystemService.ScanMediaFolderAsync(item, token: CancellationToken.None));
        }

        fileSystemService.StartAllFolderTimers();

        // 实时扫描
        _ = Ioc.Default.GetRequiredService<IFileWatchService>();

        // 加载插件
        var pluginService = Ioc.Default.GetRequiredService<IPluginService>();
        await pluginService.LoadPluginsAsync();

        // 确保播放源配置内歌词源与插件保持最新
        EnsureLyricsSearchProvidersInfo();

        // 启动周期更新检测
        var appUpdateService = Ioc.Default.GetRequiredService<IAppUpdateService>();
        appUpdateService.StartDailyCheck();

        // 启动切歌通知服务
        var nowPlayingNotificationService = Ioc.Default.GetRequiredService<INowPlayingNotificationService>();
        nowPlayingNotificationService.Initialize();

        // 向 Windows 小组件提供程序进程发布当前播放状态
        Ioc.Default.GetRequiredService<IWidgetLiveStateService>().Initialize();

        // 启动全局快捷键服务
        _ = Ioc.Default.GetRequiredService<IGlobalShortcutService>();

        // 初始化 Wallpaper Engine 联动所需的配置读取
        await Ioc.Default.GetRequiredService<IWallpaperEngineService>().InitializeAsync();

        Ioc.Default.GetRequiredService<ILogger<App>>().LogInformation(
            "Application services initialized. Media folders: {FolderCount}; plugins: {PluginCount}.",
            settingsService.AppSettings.LocalMediaFolders.Count,
            settingsService.AppSettings.PluginsInfo.Count);
    }

    private static void EnsureLyricsSearchProvidersInfo()
    {
        var settingsService = Ioc.Default.GetRequiredService<ISettingsService>();
        var pluginService = Ioc.Default.GetRequiredService<IPluginService>();

        var validPluginData = settingsService.AppSettings.PluginsInfo
            .Where(x => x.Plugin is ILyricsSource)
            .Select(p => new
            {
                Id = pluginService.GetPluginHashedId(p.Id)
            })
            .ToList();

        var validPluginIds = validPluginData.Select(x => x.Id).ToHashSet();

        foreach (var providerInfo in settingsService.AppSettings.MediaSourceProvidersInfo)
        {
            var targetList = providerInfo.LyricsSearchProvidersInfo;

            var itemsToRemove = targetList
                .Where(item => (int)item.Provider >= 1000 && !validPluginIds.Contains((int)item.Provider))
                .ToList();

            foreach (var item in itemsToRemove) targetList.Remove(item);

            var existingIds = targetList.Select(x => (int)x.Provider).ToHashSet();

            foreach (var plugin in validPluginData)
                if (!existingIds.Contains(plugin.Id))
                    targetList.Add(new LyricsSearchProviderInfo
                    {
                        Provider = (LyricsProvider)plugin.Id,
                        IsEnabled = true
                    });
        }
    }

    private static void UpdateGlobalStyles(bool useCustom)
    {
        var mergedDicts = Application.Current.Resources.MergedDictionaries;

        var fluentDict = mergedDicts.FirstOrDefault(d =>
            d.Source != null && d.Source.OriginalString.Contains("FluentStyles.xaml"));
        var defaultDict = mergedDicts.FirstOrDefault(d =>
            d.Source != null && d.Source.OriginalString.Contains("DefaultStyles.xaml"));

        if (useCustom)
        {
            if (fluentDict == null)
                mergedDicts.Add(new ResourceDictionary
                { Source = new Uri("ms-appx:///Themes/FluentStyles.xaml") });

            if (defaultDict != null) mergedDicts.Remove(defaultDict);
        }
        else
        {
            if (defaultDict == null)
                mergedDicts.Add(new ResourceDictionary
                { Source = new Uri("ms-appx:///Themes/DefaultStyles.xaml") });

            if (fluentDict != null) mergedDicts.Remove(fluentDict);
        }
    }

    private static void UpdateGlobalFontFamily(string fontFamily)
    {
        FontFamily targetFontFamily = FontFamily.XamlAutoFontFamily;
        if (!string.IsNullOrEmpty(fontFamily))
        {
            targetFontFamily = new FontFamily(fontFamily);
        }
        Application.Current.Resources["ContentControlThemeFontFamily"] = targetFontFamily;
        Application.Current.Resources["MTCMediaFontFamily"] = targetFontFamily;
        Application.Current.Resources["PivotHeaderItemFontFamily"] = targetFontFamily;
        Application.Current.Resources["PivotTitleFontFamily"] = targetFontFamily;
        Application.Current.Resources["KeyTipFontFamily"] = targetFontFamily;
    }

    private void App_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        _logger.LogError(e.Exception, "App_UnhandledException");
        e.Handled = true;
    }

    private void CurrentDomain_FirstChanceException(object? sender,
        FirstChanceExceptionEventArgs e)
    {
        // FirstChance 异常非常多（比如内部 try-catch 也会触发），通常建议只在 Debug 模式记录，或者过滤特定类型
        // _logger.LogError(e.Exception, "CurrentDomain_FirstChanceException"); 
    }

    private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        _logger.LogError(e.ExceptionObject.ToString(), "CurrentDomain_UnhandledException");
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger.LogError(e.Exception, "TaskScheduler_UnobservedTaskException");
    }
}
