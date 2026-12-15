using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Messages.AppSettings;
using BetterLyrics.Core.Messages.Playback;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Entities;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Sdk.Interfaces.Plugins;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using LyricsContentParser = BetterLyrics.Core.Helpers.Lyrics.ContentParser.LyricsContentParser;

namespace BetterLyrics.Core.Implementations.Services.GsmtcService;

public abstract partial class GsmtcServiceBase : IGsmtcService
{
    private readonly Debouncer _lyricsDebouncer = new();
    private readonly Debouncer _lyricsPresentationDebouncer = new();

    /// <summary>
    /// 上一次歌词搜索时使用的歌曲时长（秒）；&lt;= 0 表示搜索时还不知道时长。
    /// </summary>
    private double _lyricsSearchDurationSeconds;

    /// <summary>
    /// 当前这首歌因时长变化触发重搜的次数，避免时长抖动导致反复重搜。
    /// </summary>
    private int _lyricsResearchedForDuration;

    /// <summary>
    /// 最近一次成功加载的歌词（按时长重搜失败时用于回退，避免把能显示的歌词清成「未找到」）。
    /// </summary>
    private SongInfo? _lastGoodLyricsSongInfo;
    private LyricsCacheItem? _lastGoodLyricsResult;
    private LyricsData? _lastGoodLyricsData;

    /// <summary>
    /// 标记当前歌的歌词尚未搜索（切歌时重置），用于判断是否需要按时长重搜。
    /// </summary>
    private void ResetLyricsSearchDuration()
    {
        _lyricsSearchDurationSeconds = -1;
        _lyricsResearchedForDuration = 0;
    }

    /// <summary>
    /// 外部时间轴补到真实时长后调用：若上一次搜索是在「时长未知」或「时长明显不对」的状态下做的，
    /// 重搜一次，让歌词匹配能按版本时长筛选（歌词缓存键含时长，重搜不会命中旧的错误结果）。
    /// </summary>
    private void ApplyExternalDurationToLyrics(double seconds)
    {
        var searchedWithKnownDuration = _lyricsSearchDurationSeconds > 0;
        var durationMatchesSearch = searchedWithKnownDuration &&
                                    Math.Abs(_lyricsSearchDurationSeconds - seconds) <= 10;

        if (durationMatchesSearch) return;
        if (_lyricsResearchedForDuration >= 2) return;

        _lyricsResearchedForDuration++;

        _logger.LogInformation(
            "Track duration from external timeline is {Duration:F1}s (lyrics were searched with {SearchedDuration:F1}s); re-running lyrics search so the matching version can be filtered by duration.",
            seconds, _lyricsSearchDurationSeconds);

        UpdateLyrics();
    }

    /// <summary>
    /// 标记本次 <see cref="CurrentLyricsData"/> 变更是否只是译文（翻译 / 音译）的显示变化
    /// </summary>
    private bool _isPresentationUpdate;

    [ObservableProperty]
    public partial LyricsData? CurrentLyricsData { get; private set; }

    partial void OnCurrentLyricsDataChanged(LyricsData? value) =>
        SendMessage(new CurrentLyricsDataChangedMessage(value, _isPresentationUpdate));

    [ObservableProperty] public partial LyricsCacheItem? CurrentLyricsSearchResult { get; private set; }

    public void UpdateLyrics()
    {
        _ = _lyricsDebouncer.RunAsync(async token => await RefreshLyricsAsync(token));
    }

    public void UpdateLyricsPresentation()
    {
        var searchResult = CurrentLyricsSearchResult;
        if (searchResult == null)
        {
            // 没有缓存结果（例如尚未成功获取歌词）时退回到完整刷新
            UpdateLyrics();
            return;
        }

        _ = _lyricsPresentationDebouncer.RunAsync(async token =>
        {
            var lyricsParser = new LyricsContentParser();
            var lyricsData = await Task.Run(async () => await lyricsParser.ParseAsync(searchResult, token), token);

            token.ThrowIfCancellationRequested();

            // 解析期间歌曲或歌词源已经变化，本次结果作废
            if (!ReferenceEquals(CurrentLyricsSearchResult, searchResult)) return;

            _isPresentationUpdate = true;
            try
            {
                CurrentLyricsData = lyricsData;
            }
            finally
            {
                _isPresentationUpdate = false;
            }
        });
    }

    public void Receive(PluginToggleCompletedMessage message)
    {
        // Only plugins that rewrite the rendered lyrics change the current song's text.
        if (message.PluginInfo.Plugin is not (ILyricsPostProcessor or ILyricsTranslator or ILyricsTransliterator))
            return;

        UpdateLyricsPresentation();
    }

    private async Task RefreshLyricsAsync(CancellationToken token)
    {
        if (CurrentSongInfo != SongInfoExtensions.Placeholder)
        {
            var maxRetries = _settingsService.AppSettings.GeneralSettings.MaxAutoRetryCount;

            // 拿到时长后对同一首歌重搜时，上一次的歌词仍然可用：搜到之前不清屏，搜挂了也不退回「未找到」
            var canRestorePrevious = _lastGoodLyricsResult != null &&
                                     _lastGoodLyricsSongInfo != null &&
                                     _lastGoodLyricsSongInfo.Title == CurrentSongInfo.Title &&
                                     _lastGoodLyricsSongInfo.Artist == CurrentSongInfo.Artist;

            CurrentLyricsSearchResult = null;

            // 记录本次搜索实际使用的时长，用于判断时长补齐后是否需要重搜
            _lyricsSearchDurationSeconds = CurrentSongInfo.Duration;

            for (var attempt = 1; attempt <= maxRetries; attempt++)
            {
                if (!canRestorePrevious) CurrentLyricsData = LyricsData.GetLoadingPlaceholder(attempt, maxRetries);

                try
                {
                    CurrentLyricsSearchResult = await Task.Run(async () => await _lyrcsSearchService.SearchSmartlyAsync(
                        CurrentSongInfo, CurrentMediaSourceProviderInfo?.LyricsSearchType, token), token);

                    break;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Lyrics search attempt {Attempt}/{MaxRetries} failed for {Title} - {Artist}.",
                        attempt, maxRetries, CurrentSongInfo.Title, CurrentSongInfo.Artist);

                    if (attempt == maxRetries) break;

                    await Task.Delay((attempt * 2 - 1) * 1000, token);
                }
            }

            if (CurrentLyricsSearchResult != null)
            {
                LogLyricsVersionCheck(CurrentLyricsSearchResult);

                var lyricsParser = new LyricsContentParser();

                CurrentLyricsData = await Task.Run(async () => await lyricsParser.ParseAsync(CurrentLyricsSearchResult, token), token);

                _lastGoodLyricsSongInfo = CurrentSongInfo;
                _lastGoodLyricsResult = CurrentLyricsSearchResult;
                _lastGoodLyricsData = CurrentLyricsData;
            }
            else if (canRestorePrevious)
            {
                _logger.LogWarning(
                    "Lyrics re-search for {Title} - {Artist} returned nothing; keeping the previously loaded lyrics.",
                    CurrentSongInfo.Title, CurrentSongInfo.Artist);

                CurrentLyricsSearchResult = _lastGoodLyricsResult;
                CurrentLyricsData = _lastGoodLyricsData;
            }
        }
        else
        {
            CurrentLyricsSearchResult = null;
        }

        if (CurrentLyricsSearchResult == null) CurrentLyricsData = LyricsDataExtensions.NotFoundPlaceholder;
    }

    /// <summary>
    /// 把「歌词自带时长」与「实际播放时长」比对一次并写日志。
    /// 两者差距过大说明配到的是同一首歌的另一个版本（例如 4:23 与 4:48），
    /// 这种歌词的时间轴与当前音频对不上，表现为整体错位且越往后差得越多。
    /// </summary>
    private void LogLyricsVersionCheck(LyricsCacheItem result)
    {
        if (result.Duration is not double lyricDuration) return;

        var trackDuration = CurrentSongInfo.Duration;
        if (trackDuration <= 1) return;

        var diff = Math.Abs(lyricDuration - trackDuration);

        if (diff > 10)
        {
            _logger.LogWarning(
                "Lyrics version mismatch from {Provider} for {Title} - {Artist}: lyric duration {LyricDuration:F1}s vs track duration {TrackDuration:F1}s (diff {Diff:F1}s), lyrics may be out of sync.",
                result.Provider, result.Title, result.Artist, lyricDuration, trackDuration, diff);
        }
        else
        {
            _logger.LogInformation(
                "Lyrics version check passed ({Provider}) for {Title} - {Artist}: lyric {LyricDuration:F1}s vs track {TrackDuration:F1}s.",
                result.Provider, result.Title, result.Artist, lyricDuration, trackDuration);
        }
    }
}
