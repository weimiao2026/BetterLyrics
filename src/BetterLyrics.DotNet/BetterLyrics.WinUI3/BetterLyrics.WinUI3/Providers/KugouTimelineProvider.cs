using BetterLyrics.Core.Interfaces.Providers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace BetterLyrics.WinUI3.Providers;

/// <summary>
/// 酷狗音乐专用时间轴读取器（只读，不注入、不写内存）。
/// <para>
/// 背景：酷狗向 Windows SMTC 上报的播放进度与总时长恒为 0，歌词只能靠本地时钟推进，
/// 切歌时的检测延迟会变成整首固定偏差，拖动进度条后永久错位。
/// </para>
/// <para>
/// 定位方式（酷狗 20.1.71 实测）：播放器对象没有固定的全局指针，改用类型特征定位——
/// kugou.dll 里该对象的构造函数会连续写入 4 个虚表指针，再初始化 +0x20/+0x28/+0x30 并把 +0x38 置为 100。
/// 在 .text 段里搜这段机器码（RIP 相对位移按通配处理）即可推出虚表地址；
/// 再到可读写私有内存里找「首 8 字节等于该虚表、字段取值合理」的对象，优先取总时长不为 0 的那份。
/// 对象内 +0x40 是当前播放位置、+0xF8 是总时长，单位都是 100 纳秒；
/// 同对象的 +0x30 与 +0x154 是本曲累计播放时长，拖动后不跳变，不能当播放位置用。
/// </para>
/// </summary>
public sealed class KugouTimelineProvider : IKugouTimelineProvider
{
    private const string KuGouProcessName = "KuGou";
    private const string PlayerModuleName = "kgplayer.dll";
    private const string KugouModuleName = "kugou.dll";

    /// <summary>
    /// 100 纳秒 -> 秒
    /// </summary>
    private const double RawToSeconds = 1e-7;

    /// <summary>
    /// 播放位置 / 总时长合理上限：4 小时（100ns 单位）
    /// </summary>
    private const long MaxTrackTicks = 4L * 3600 * 1000 * 10_000;

    private const int PositionOffset = 0x40;
    private const int DurationOffset = 0xF8;
    private const int ObjectReadBytes = 0x100;

    private const long MaxRegionBytes = 256L * 1024 * 1024;
    private const int ScanChunkBytes = 4 * 1024 * 1024;
    private const int MaxTextBytes = 128 * 1024 * 1024;

    private const int TrackPollMs = 200;
    private const int RetryDelayMs = 2000;
    private const int RescanIntervalMs = 5000;

    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint Synchronize = 0x00100000;

    private const int Th32CsSnapModule = 0x00000008;
    private const int Th32CsSnapModule32 = 0x00000010;

    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint PageReadWrite = 0x04;
    private const uint PageGuard = 0x100;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>
    /// 播放器对象构造函数特征：4 次「lea rax,[rip+x]; mov [rcx(+disp)],rax」，随后初始化 4 个字段。
    /// -1 表示通配（RIP 相对位移）。
    /// </summary>
    private static readonly short[] CtorPattern =
    {
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x01,
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x41, 0x08,
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x41, 0x10,
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x41, 0x18,
        0x44, 0x89, 0x71, 0x20, 0x4C, 0x89, 0x71, 0x28, 0x4C, 0x89, 0x71, 0x30,
        0xC7, 0x41, 0x38, 0x64, 0x00, 0x00, 0x00
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32
    {
        public int dwSize;
        public int th32ModuleID;
        public int th32ProcessID;
        public int GlblcntUsage;
        public int ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(int flags, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32FirstW(IntPtr snapshot, ref MODULEENTRY32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32NextW(IntPtr snapshot, ref MODULEENTRY32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address, out MEMORY_BASIC_INFORMATION info, IntPtr length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly ILogger<KugouTimelineProvider> _logger;
    private readonly object _gate = new();

    private Thread? _worker;
    private volatile bool _running;
    private volatile bool _isPlaying;

    private IntPtr _hProcess = IntPtr.Zero;
    private int _processId;
    private long _kugouBase;
    private uint _kugouSize;
    private long _vtable;
    private long _object;
    private long _durationTicks;

    private bool _isTracking;
    private long _lastRaw = -1;
    private long _lastEmittedMs = -1;
    private long _lastEmittedDurationTicks = -1;

    public KugouTimelineProvider(ILogger<KugouTimelineProvider> logger)
    {
        _logger = logger;
    }

    public event Action<double, double>? OnPositionChanged;

    public bool IsTracking => _isTracking;

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "KugouTimelineProvider"
            };
            _worker.Start();
            _logger.LogInformation("[KuGou] timeline reader started");
        }
    }

    public void Stop()
    {
        Thread? worker;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            worker = _worker;
            _worker = null;
        }

        try
        {
            worker?.Join(1500);
        }
        catch
        {
            // ignore
        }

        ResetTracking();
        _logger.LogInformation("[KuGou] timeline reader stopped");
    }

    public void SetPlaying(bool isPlaying)
    {
        _isPlaying = isPlaying;
    }

    private void WorkerLoop()
    {
        var nextScanAt = 0L;
        while (_running)
        {
            try
            {
                if (!_isTracking)
                {
                    if (Environment.TickCount64 < nextScanAt)
                    {
                        SleepInterruptible(200);
                        continue;
                    }

                    nextScanAt = Environment.TickCount64 + RescanIntervalMs;
                    if (!TryLocate()) SleepInterruptible(RetryDelayMs);
                    continue;
                }

                if (!TrackOnce()) ResetTracking();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[KuGou] timeline worker error");
                ResetTracking();
                SleepInterruptible(RetryDelayMs);
            }
        }

        ResetTracking();
    }

    private void SleepInterruptible(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (_running && Environment.TickCount64 < end) Thread.Sleep(50);
    }

    private void ResetTracking()
    {
        if (_isTracking)
            _logger.LogInformation("[KuGou] tracking reset (pid={pid}, object=0x{addr:X})", _processId, _object);

        _isTracking = false;
        _object = 0;
        _vtable = 0;
        _lastRaw = -1;
        _lastEmittedMs = -1;
        _lastEmittedDurationTicks = -1;

        if (_hProcess != IntPtr.Zero)
        {
            CloseHandle(_hProcess);
            _hProcess = IntPtr.Zero;
        }
    }

    private bool TryLocate()
    {
        CloseProcess();

        foreach (var process in Process.GetProcessesByName(KuGouProcessName))
        {
            int pid;
            try
            {
                pid = process.Id;
            }
            catch
            {
                continue;
            }

            long baseAddress;
            uint moduleSize;
            if (!TryFindPlayerModules(pid, out baseAddress, out moduleSize)) continue;

            var handle = OpenProcess(ProcessQueryInformation | ProcessVmRead | Synchronize, false, pid);
            if (handle == IntPtr.Zero) continue;

            _hProcess = handle;
            _processId = pid;
            _kugouBase = baseAddress;
            _kugouSize = moduleSize;

            var vtable = LocateVtable();
            if (vtable is null)
            {
                _logger.LogInformation("[KuGou] constructor pattern not found in pid {pid}, version unsupported", pid);
                CloseProcess();
                continue;
            }

            _vtable = vtable.Value;
            var found = FindObject(vtable.Value);
            if (found is null)
            {
                _logger.LogInformation("[KuGou] player object not found in pid {pid}", pid);
                CloseProcess();
                continue;
            }

            _object = found.Value;
            long position;
            long duration;
            if (!TryReadObject(_object, out position, out duration))
            {
                CloseProcess();
                continue;
            }

            _durationTicks = duration;
            _isTracking = true;
            _logger.LogInformation(
                "[KuGou] attached: pid={pid} vtable=0x{vtable:X} object=0x{object:X} position={pos:F2}s duration={dur:F2}s",
                pid, _vtable, _object, position * RawToSeconds, duration * RawToSeconds);
            return true;
        }

        CloseProcess();
        return false;
    }

    private void CloseProcess()
    {
        _object = 0;
        _vtable = 0;
        if (_hProcess != IntPtr.Zero)
        {
            CloseHandle(_hProcess);
            _hProcess = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 酷狗是 CEF 多进程结构，只有同时加载 kgplayer.dll 与 kugou.dll 的进程持有播放器对象。
    /// </summary>
    private static bool TryFindPlayerModules(int pid, out long kugouBase, out uint kugouSize)
    {
        kugouBase = 0;
        kugouSize = 0;

        var snapshot = IntPtr.Zero;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            snapshot = CreateToolhelp32Snapshot(Th32CsSnapModule | Th32CsSnapModule32, pid);
            if (snapshot != InvalidHandleValue) break;
        }

        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue) return false;

        var hasPlayer = false;
        var hasKugou = false;
        var entry = new MODULEENTRY32();
        entry.dwSize = Marshal.SizeOf(typeof(MODULEENTRY32));

        try
        {
            if (!Module32FirstW(snapshot, ref entry)) return false;
            do
            {
                if (string.Equals(entry.szModule, PlayerModuleName, StringComparison.OrdinalIgnoreCase))
                {
                    hasPlayer = true;
                }
                else if (string.Equals(entry.szModule, KugouModuleName, StringComparison.OrdinalIgnoreCase))
                {
                    hasKugou = true;
                    kugouBase = entry.modBaseAddr.ToInt64();
                    kugouSize = entry.modBaseSize;
                }

                entry.dwSize = Marshal.SizeOf(typeof(MODULEENTRY32));
            } while (Module32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return hasPlayer && hasKugou && kugouBase != 0 && kugouSize != 0;
    }

    private bool ReadBytes(long address, int size, out byte[] buffer)
    {
        buffer = new byte[size];
        if (_hProcess == IntPtr.Zero) return false;
        return ReadProcessMemory(_hProcess, new IntPtr(address), buffer, new IntPtr(size), out var read)
               && read.ToInt64() == size;
    }

    private long? LocateVtable()
    {
        if (!ReadBytes(_kugouBase, 0x1000, out var header)) return null;

        var peOffset = BitConverter.ToUInt32(header, 0x3C);
        if (peOffset > header.Length - 24) return null;
        if (header[peOffset] != 'P' || header[peOffset + 1] != 'E') return null;

        var sectionCount = BitConverter.ToUInt16(header, (int)peOffset + 6);
        var optionalSize = BitConverter.ToUInt16(header, (int)peOffset + 20);
        var sectionTable = (int)peOffset + 24 + optionalSize;

        uint textRva = 0;
        uint textSize = 0;
        var found = false;

        for (var i = 0; i < sectionCount; i++)
        {
            var entry = sectionTable + i * 40;
            if (entry + 40 > header.Length) return null;
            var name = System.Text.Encoding.ASCII.GetString(header, entry, 8).TrimEnd('\0');
            if (name != ".text") continue;
            textSize = BitConverter.ToUInt32(header, entry + 8);
            textRva = BitConverter.ToUInt32(header, entry + 12);
            found = true;
            break;
        }

        if (!found || textSize == 0 || textSize > MaxTextBytes) return null;
        if ((ulong)textRva + textSize > _kugouSize) return null;
        if (!ReadBytes(_kugouBase + textRva, (int)textSize, out var text)) return null;

        var vtables = new HashSet<long>();
        var patternLength = CtorPattern.Length;

        for (var i = 0; i + patternLength <= text.Length; i++)
        {
            if (text[i] != 0x48) continue;

            var matched = true;
            for (var j = 0; j < patternLength; j++)
            {
                if (CtorPattern[j] >= 0 && text[i + j] != (byte)CtorPattern[j])
                {
                    matched = false;
                    break;
                }
            }

            if (!matched) continue;

            var displacement = BitConverter.ToInt32(text, i + 3);
            var rva = (long)textRva + i + 7 + displacement;
            if (rva > 0 && rva + 8 <= _kugouSize) vtables.Add(rva);
        }

        // 构造与析构都会写入同一组虚表；只有全部命中指向同一个虚表时才认为版本兼容。
        if (vtables.Count != 1) return null;

        foreach (var rva in vtables) return _kugouBase + rva;
        return null;
    }

    private bool TryReadObject(long obj, out long position, out long duration)
    {
        position = 0;
        duration = 0;

        if (!ReadBytes(obj, ObjectReadBytes, out var buffer)) return false;
        if (BitConverter.ToInt64(buffer, 0) != _vtable) return false;

        position = BitConverter.ToInt64(buffer, PositionOffset);
        duration = BitConverter.ToInt64(buffer, DurationOffset);

        if (position < 0 || position > MaxTrackTicks) return false;
        if (duration < 0 || duration > MaxTrackTicks) return false;
        return true;
    }

    private long? FindObject(long vtable)
    {
        long fallback = 0;
        var info = new MEMORY_BASIC_INFORMATION();
        var infoSize = Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION));
        var vtableBytes = BitConverter.GetBytes(vtable);
        long address = 0x10000;

        while (VirtualQueryEx(_hProcess, new IntPtr(address), out info, new IntPtr(infoSize)) != IntPtr.Zero)
        {
            var baseAddress = info.BaseAddress.ToInt64();
            var regionSize = info.RegionSize.ToInt64();
            if (regionSize <= 0) break;

            var next = baseAddress + regionSize;
            if (next <= address) break;

            var candidate = info.State == MemCommit
                            && info.Type == MemPrivate
                            && (info.Protect & 0xFF) == PageReadWrite
                            && (info.Protect & PageGuard) == 0
                            && regionSize <= MaxRegionBytes;

            if (candidate)
            {
                for (long offset = 0; offset < regionSize; offset += ScanChunkBytes)
                {
                    var size = (int)Math.Min((long)ScanChunkBytes, regionSize - offset);
                    if (!ReadBytes(baseAddress + offset, size, out var chunk)) continue;

                    for (var i = 0; i + 8 <= size; i += 8)
                    {
                        if (chunk[i] != vtableBytes[0] || chunk[i + 1] != vtableBytes[1] ||
                            chunk[i + 2] != vtableBytes[2] || chunk[i + 3] != vtableBytes[3]) continue;
                        if (BitConverter.ToInt64(chunk, i) != vtable) continue;

                        var obj = baseAddress + offset + i;
                        if (!TryReadObject(obj, out var _, out var duration)) continue;
                        if (duration > 0) return obj;
                        if (fallback == 0) fallback = obj;
                    }
                }
            }

            address = next;
        }

        return fallback == 0 ? null : fallback;
    }

    private bool TrackOnce()
    {
        if (!TryReadObject(_object, out var raw, out var duration))
        {
            _logger.LogInformation("[KuGou] player object released, relocating");
            return false;
        }

        if (duration != _durationTicks)
        {
            _durationTicks = duration;
            _logger.LogInformation("[KuGou] duration={dur:F2}s", duration * RawToSeconds);
        }

        if (raw == _lastRaw)
        {
            Thread.Sleep(TrackPollMs);
            return true;
        }

        var delta = _lastRaw < 0 ? 0 : raw - _lastRaw;
        var jumpSeconds = Math.Abs(delta) * RawToSeconds;

        // 切歌归零或拖动进度条都会出现明显跳变，按新位置直接同步。
        if (_lastRaw >= 0 && jumpSeconds > 3.0)
        {
            _logger.LogInformation("[KuGou] position jumped {from:F2}s -> {to:F2}s", _lastRaw * RawToSeconds, raw * RawToSeconds);
        }

        _lastRaw = raw;

        var seconds = raw * RawToSeconds;
        if (seconds < 0) seconds = 0;

        var durationSeconds = duration > 0 ? duration * RawToSeconds : 0;

        var ms = (long)(seconds * 1000);
        if (ms != _lastEmittedMs || duration != _lastEmittedDurationTicks)
        {
            _lastEmittedMs = ms;
            _lastEmittedDurationTicks = duration;
            OnPositionChanged?.Invoke(seconds, durationSeconds);
        }

        Thread.Sleep(TrackPollMs);
        return true;
    }
}