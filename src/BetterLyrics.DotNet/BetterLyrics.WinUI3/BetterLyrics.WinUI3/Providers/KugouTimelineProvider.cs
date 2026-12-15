using BetterLyrics.Core.Interfaces.Providers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
/// 实测：酷狗把真实播放位置以 DirectShow REFERENCE_TIME（单位 100 纳秒）存在内存里，
/// 早前的扫描按毫秒/秒去比对，所以全部漏掉（3 秒应涨 3000，实际涨 3000 万）。
/// 该字段位于堆对象且没有模块级静态指针，因此采用「会话内定位一次 + 缓存地址 + 失效后后台重定位」。
/// </para>
/// </summary>
public sealed class KugouTimelineProvider : IKugouTimelineProvider
{
    private const string KuGouProcessName = "KuGou";

    /// <summary>
    /// 100 纳秒 -> 秒
    /// </summary>
    private const double RawToSeconds = 1e-7;

    /// <summary>
    /// 位置合理范围：0.5 秒 ~ 1 小时（100ns 单位）
    /// </summary>
    private const long MinRaw = 5_000_000;

    private const long MaxRaw = 36_000_000_000;

    private const int MaxProcesses = 6;
    private const long MaxScanBytes = 900L * 1024 * 1024;
    private const int ChunkSize = 4 * 1024 * 1024;
    private const int TrackPollMs = 200;
    private const int LocateGapMs = 3000;

    /// <summary>
    /// 播放位置每秒应增长 1000 万（100ns）
    /// </summary>
    private const double RatePerSecond = 1e7;

    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;

    private readonly ILogger<KugouTimelineProvider> _logger;
    private readonly object _gate = new();

    private Thread? _worker;
    private volatile bool _running;
    private volatile bool _isPlaying;

    private IntPtr _hProcess = IntPtr.Zero;
    private int _processId;
    private long _address;
    private bool _isTracking;

    private long _lastRaw = -1;
    private long _lastEmittedMs = -1;
    private int _stallMs;
    private int _badReadCount;

    private byte[] _buffer = new byte[ChunkSize];

    public KugouTimelineProvider(ILogger<KugouTimelineProvider> logger)
    {
        _logger = logger;
    }

    public event Action<double>? OnPositionChanged;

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
        while (_running)
        {
            try
            {
                if (!_isTracking)
                {
                    if (!TryLocate())
                    {
                        SleepInterruptible(2000);
                        continue;
                    }

                    continue;
                }

                if (!TrackOnce()) ResetTracking();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[KuGou] timeline worker error");
                ResetTracking();
                SleepInterruptible(2000);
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
            _logger.LogInformation("[KuGou] tracking reset (pid={pid}, address=0x{addr:X})", _processId, _address);

        _isTracking = false;
        _address = 0;
        _processId = 0;
        _lastRaw = -1;
        _lastEmittedMs = -1;
        _stallMs = 0;
        _badReadCount = 0;

        if (_hProcess != IntPtr.Zero)
        {
            try
            {
                CloseHandle(_hProcess);
            }
            catch
            {
                // ignore
            }

            _hProcess = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 定位：按值域挑候选 -> 3 秒差分 -> 逐 500ms 线性校验。
    /// </summary>
    private bool TryLocate()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(KuGouProcessName)
                .OrderByDescending(p => p.MainWindowHandle != IntPtr.Zero)
                .ThenByDescending(p => p.WorkingSet64)
                .Take(MaxProcesses)
                .ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[KuGou] enumerate processes failed");
            return false;
        }

        if (processes.Length == 0)
        {
            _logger.LogDebug("[KuGou] no KuGou process, skip locating");
            return false;
        }

        _logger.LogInformation("[KuGou] locating timeline, candidates: {pids}",
            string.Join(", ", processes.Select(p => $"{p.Id}({p.WorkingSet64 / 1024 / 1024}MB)")));

        foreach (var process in processes)
        {
            if (!_running) return false;

            var pid = process.Id;
            var hProcess = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
            if (hProcess == IntPtr.Zero)
            {
                _logger.LogDebug("[KuGou] OpenProcess failed for {pid}", pid);
                continue;
            }

            var attached = false;

            try
            {
                var candidates = CollectCandidates(hProcess, pid);
                if (candidates.Count == 0)
                {
                    _logger.LogInformation("[KuGou] pid {pid}: no candidates", pid);
                    continue;
                }

                _logger.LogInformation("[KuGou] pid {pid}: {count} candidates, waiting {gap}ms for diff",
                    pid, candidates.Count, LocateGapMs);

                var sw = Stopwatch.StartNew();
                SleepInterruptible(LocateGapMs);
                sw.Stop();
                if (!_running) break;

                var expected = sw.Elapsed.TotalSeconds * RatePerSecond;
                var survivors = FilterByRate(hProcess, candidates, expected, expected * 0.25);

                _logger.LogInformation("[KuGou] pid {pid}: {count} survivors after {ms}ms diff",
                    pid, survivors.Count, (long)sw.Elapsed.TotalMilliseconds);

                if (survivors.Count == 0) continue;

                var best = Validate(hProcess, survivors.Select(x => x.Address).ToList());
                if (best == 0)
                {
                    _logger.LogInformation("[KuGou] pid {pid}: no candidate passed linear check", pid);
                    continue;
                }

                _hProcess = hProcess;
                _processId = pid;
                _address = best;
                _isTracking = true;
                attached = true;

                _logger.LogInformation(
                    "[KuGou] located: pid={pid} address=0x{addr:X} position={seconds:F3}s",
                    pid, best, ReadRaw(_hProcess, best) * RawToSeconds);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[KuGou] locating failed on pid {pid}", pid);
            }
            finally
            {
                if (!attached)
                {
                    try
                    {
                        CloseHandle(hProcess);
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }
        }

        _logger.LogInformation("[KuGou] timeline not found in this round");
        return false;
    }

    private readonly record struct Candidate(long Address, long Value);

    private List<Candidate> CollectCandidates(IntPtr hProcess, int pid)
    {
        var result = new List<Candidate>(1 << 20);
        long address = 0x10000;
        long scanned = 0;
        var mbiSize = Marshal.SizeOf<MemoryBasicInformation>();

        while (_running && VirtualQueryEx(hProcess, (IntPtr)address, out var mbi, (IntPtr)mbiSize))
        {
            var regionBase = mbi.BaseAddress.ToInt64();
            var regionSize = mbi.RegionSize.ToInt64();
            if (regionSize <= 0) break;

            address = regionBase + regionSize;

            if (mbi.State != MemCommit) continue;

            var protect = mbi.Protect & 0xFF;
            if (protect != 0x04 && protect != 0x08 && protect != 0x40 && protect != 0x80) continue;

            if (scanned + regionSize > MaxScanBytes) regionSize = MaxScanBytes - scanned;
            if (regionSize <= 0) break;

            for (long offset = 0; offset < regionSize; offset += ChunkSize)
            {
                if (!_running) return result;

                var want = (int)Math.Min(ChunkSize, regionSize - offset);
                if (_buffer.Length < want) _buffer = new byte[want];

                if (!ReadProcessMemory(hProcess, (IntPtr)(regionBase + offset), _buffer, want, out var read)) continue;

                var n = (int)read;
                for (var i = 0; i + 8 <= n; i += 4)
                {
                    // 快速过滤：100ns 位置的高 3 字节必为 0，第 5 字节不超过 0x08
                    if (_buffer[i + 5] != 0 || _buffer[i + 6] != 0 || _buffer[i + 7] != 0) continue;
                    if (_buffer[i + 4] > 0x08) continue;

                    var value = BitConverter.ToInt64(_buffer, i);
                    if (value >= MinRaw && value <= MaxRaw) result.Add(new Candidate(regionBase + offset + i, value));
                }
            }

            scanned += regionSize;
            if (scanned >= MaxScanBytes) break;
        }

        _logger.LogDebug("[KuGou] pid {pid}: scanned {mb}MB", pid, scanned / 1024 / 1024);
        return result;
    }

    /// <summary>
    /// 两次采样间隔内，位置必须按 1 秒/秒 的速率推进
    /// </summary>
    private List<Candidate> FilterByRate(IntPtr hProcess, List<Candidate> candidates, double expected, double tolerance)
    {
        var result = new List<Candidate>(Math.Max(16, candidates.Count / 1000));

        foreach (var candidate in candidates)
        {
            var value = ReadRaw(hProcess, candidate.Address);
            if (value < MinRaw || value > MaxRaw) continue;

            var delta = value - candidate.Value;
            if (Math.Abs(delta - expected) > tolerance) continue;

            result.Add(new Candidate(candidate.Address, value));
        }

        return result;
    }

    /// <summary>
    /// 连续两次 500ms 采样都必须线性推进，取最接近理论值的一个
    /// </summary>
    private long Validate(IntPtr hProcess, List<long> addresses)
    {
        const int roundGapMs = 500;
        const int maxCheck = 64;

        var pool = addresses.Take(maxCheck).ToList();
        if (pool.Count == 0) return 0;

        var expected = roundGapMs / 1000.0 * RatePerSecond;

        var first = new long[pool.Count];
        for (var i = 0; i < pool.Count; i++) first[i] = ReadRaw(hProcess, pool[i]);

        Thread.Sleep(roundGapMs);

        var second = new long[pool.Count];
        for (var i = 0; i < pool.Count; i++) second[i] = ReadRaw(hProcess, pool[i]);

        Thread.Sleep(roundGapMs);

        var bestAddress = 0L;
        var bestScore = double.MaxValue;

        for (var i = 0; i < pool.Count; i++)
        {
            var third = ReadRaw(hProcess, pool[i]);
            if (first[i] < MinRaw || second[i] < MinRaw || third < MinRaw) continue;

            var d1 = second[i] - first[i];
            var d2 = third - second[i];

            if (d1 <= 0 || d2 <= 0) continue;
            if (Math.Abs(d1 - expected) > expected * 0.3) continue;
            if (Math.Abs(d2 - expected) > expected * 0.3) continue;

            var score = Math.Abs(d1 - expected) + Math.Abs(d2 - expected);
            if (score >= bestScore) continue;

            bestScore = score;
            bestAddress = pool[i];
        }

        return bestAddress;
    }

    /// <summary>
    /// 跟踪：每 200ms 读一次缓存地址，失联或长时间不推进时重新定位
    /// </summary>
    private bool TrackOnce()
    {
        if (_hProcess == IntPtr.Zero || _address == 0) return false;

        var raw = ReadRaw(_hProcess, _address);
        if (raw < MinRaw || raw > MaxRaw * 2)
        {
            if (++_badReadCount > 10)
            {
                _logger.LogInformation("[KuGou] address invalid (raw={raw}), relocating", raw);
                return false;
            }

            Thread.Sleep(TrackPollMs);
            return _running;
        }

        _badReadCount = 0;

        if (raw == _lastRaw)
        {
            if (_isPlaying) _stallMs += TrackPollMs;

            if (_stallMs > 3000)
            {
                _logger.LogInformation("[KuGou] position stalled while playing, relocating");
                return false;
            }
        }
        else
        {
            _stallMs = 0;
        }

        _lastRaw = raw;

        var seconds = raw * RawToSeconds;
        var ms = (long)(seconds * 1000);

        // 变化超过 50ms 才推送，避免 200ms 轮询产生大量无意义消息；
        // 拖动进度条造成的跳变（含向后跳）同样会满足这个条件，因此能立刻纠正。
        if (_lastEmittedMs < 0 || Math.Abs(ms - _lastEmittedMs) >= 50)
        {
            _lastEmittedMs = ms;
            OnPositionChanged?.Invoke(seconds);
        }

        Thread.Sleep(TrackPollMs);
        return _running;
    }

    private static long ReadRaw(IntPtr hProcess, long address)
    {
        var buf = new byte[8];
        if (!ReadProcessMemory(hProcess, (IntPtr)address, buf, 8, out var read) || (long)read != 8) return -1;
        return BitConverter.ToInt64(buf, 0);
    }

    #region Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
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
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddress, byte[] buffer, int size,
        out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualQueryEx(IntPtr hProcess, IntPtr address, out MemoryBasicInformation mbi,
        IntPtr length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    #endregion
}