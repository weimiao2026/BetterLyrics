namespace BetterLyrics.Core.Interfaces.Providers;

/// <summary>
/// 酷狗音乐专用时间轴读取器：酷狗向 SMTC 上报的播放进度恒为 0，
/// 这里通过只读内存的方式补齐真实播放位置（跟随拖动进度条与切歌）。
/// </summary>
public interface IKugouTimelineProvider
{
    /// <summary>
    /// 播放位置变化（单位：秒）。第二个参数是本曲总时长（单位：秒，未知时为 0）。
    /// 酷狗向 SMTC 同时上报 0 的位置与 0 的时长，这里把读到的真实时长一并传出，
    /// 供歌词搜索按版本筛选、任务栏进度等使用。
    /// </summary>
    event Action<double, double>? OnPositionChanged;

    /// <summary>
    /// 是否已经定位到有效字段并处于跟踪状态
    /// </summary>
    bool IsTracking { get; }

    /// <summary>
    /// 开始为当前酷狗会话定位并跟踪播放位置
    /// </summary>
    void Start();

    /// <summary>
    /// 停止定位与跟踪，并释放进程句柄
    /// </summary>
    void Stop();

    /// <summary>
    /// 播放器播放状态变化，用于判断位置是否应当推进
    /// </summary>
    void SetPlaying(bool isPlaying);
}