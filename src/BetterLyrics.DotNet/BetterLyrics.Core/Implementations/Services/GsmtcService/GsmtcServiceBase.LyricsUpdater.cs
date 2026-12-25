using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Messages.AppSettings;
using BetterLyrics.Core.Messages.Playback;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Entities;
using BetterLyrics.Core.Models.Http;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Sdk.Interfaces.Plugins;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using LyricsContentParser = BetterLyrics.Core.Helpers.Lyrics.ContentParser.LyricsContentParser;

namespace BetterLyrics.Core.Implementations.Services.GsmtcService;

public abstract partial class GsmtcServiceBase : IGsmtcService
{
    private readonly Debouncer _lyricsDebouncer = new();
    private readonly Debouncer _lyricsPresentationDebouncer = new();
    private (LyricsCacheItem Result, OhMyGoMusicLyrics Source)? _ohMyGoMusicLyricsSnapshot;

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

        var sourceLyrics = _ohMyGoMusicLyricsSnapshot is { } snapshot &&
                           ReferenceEquals(snapshot.Result, searchResult)
            ? snapshot.Source
            : null;
        _ = _lyricsPresentationDebouncer.RunAsync(async token =>
        {
            var lyricsParser = new LyricsContentParser();
            var lyricsData = await Task.Run(async () => await lyricsParser.ParseAsync(searchResult, token), token);

            token.ThrowIfCancellationRequested();

            // 解析期间歌曲或歌词源已经变化，本次结果作废
            if (!ReferenceEquals(CurrentLyricsSearchResult, searchResult)) return;

            // 显示开关只重排现有歌词，不能丢失来源单独提供的逐字时间。
            if (sourceLyrics != null) OhMyGoMusicLyricsAdapter.ApplyWordTimes(lyricsData, sourceLyrics);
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
        _ohMyGoMusicLyricsSnapshot = null;
        if (CurrentSongInfo != SongInfoExtensions.Placeholder)
        {
            var maxRetries = _settingsService.AppSettings.GeneralSettings.MaxAutoRetryCount;
            CurrentLyricsSearchResult = null;

            if (PlayerIdHelper.IsOhMyGoMusic(CurrentSongInfo.PlayerId))
            {
                // 必须先确认音源，再查本地记录；同名的另一版本不能撤销本曲的手动覆盖。
                var song = CurrentSongInfo;
                var status = await ReadMyGoStatusAsync(song, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(CurrentSongInfo, song)) return;
                var identity = song.LyricsIdentity();
                var mapping = await Ioc.Default.GetRequiredService<ISongSearchMapService>().TryGetMappingAsync(song, token);
                if (mapping?.IsMarkedAsPureMusic == true)
                {
                    var item = mapping.PureMusicItem();
                    var data = await new LyricsContentParser().ParseAsync(item, token);
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(CurrentSongInfo, song) || identity != song.LyricsIdentity()) return;
                    CurrentLyricsSearchResult = item;
                    CurrentLyricsData = data;
                    return;
                }
                var sourceLyrics = mapping?.MyGoOverrideSaved == true ? null : mapping?.ManualLyrics?.TimedLyrics;
                if (sourceLyrics == null && status != null) sourceLyrics = await TryGetOhMyGoMusicLyricsAsync(status, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(CurrentSongInfo, song) || identity != song.LyricsIdentity()) return;
                bool cleared = status != null && status.LyricsOrigin != "override";
                if (mapping?.MyGoOverrideSaved == true && cleared &&
                    mapping.ManualLyrics != null)
                {
                    // MyGo 已清除覆盖时同时废弃本地备份，避免下次离线或重开又显示被撤销的歌词。
                    mapping.ManualLyrics = null;
                    await Ioc.Default.GetRequiredService<ISongSearchMapService>().SaveMappingAsync(mapping);
                }
                if (sourceLyrics == null && mapping?.MyGoOverrideSaved == true && status == null)
                    sourceLyrics = mapping.ManualLyrics?.TimedLyrics;
                if (sourceLyrics != null)
                {
                    var cacheItem = OhMyGoMusicLyricsAdapter.ToCacheItem(sourceLyrics);
                    if (!string.IsNullOrWhiteSpace(cacheItem.Raw))
                    {
                        cacheItem.CopyFromSongInfo(CurrentSongInfo);
                        CurrentLyricsSearchResult = cacheItem;
                        var parser = new LyricsContentParser();
                        var lyricsData = await Task.Run(async () => await parser.ParseAsync(cacheItem, token), token);
                        token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(CurrentSongInfo, song) || identity != song.LyricsIdentity()) return;
                        OhMyGoMusicLyricsAdapter.ApplyWordTimes(lyricsData, sourceLyrics);
                        _ohMyGoMusicLyricsSnapshot = (cacheItem, sourceLyrics);
                        CurrentLyricsData = lyricsData;
                        return;
                    }
                }
                if (mapping?.MyGoOverrideSaved == true &&
                    (cleared || mapping.ManualLyrics == null))
                {
                    CurrentLyricsData = LyricsDataExtensions.NotFoundPlaceholder;
                    return;
                }
            }

            for (var attempt = 1; attempt <= maxRetries; attempt++)
            {
                CurrentLyricsData = LyricsData.GetLoadingPlaceholder(attempt, maxRetries);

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
                var lyricsParser = new LyricsContentParser();

                CurrentLyricsData = await Task.Run(async () => await lyricsParser.ParseAsync(CurrentLyricsSearchResult, token), token);
            }
        }
        else
        {
            CurrentLyricsSearchResult = null;
        }

        if (CurrentLyricsSearchResult == null) CurrentLyricsData = LyricsDataExtensions.NotFoundPlaceholder;
    }

    private bool ApplyMyGoStatus(OhMyGoMusicStatus status)
    {
        var previous = CurrentSongInfo.MyGoKey;
        CurrentOhMyGoMusicStatus = status;
        if (previous?.Source == status.SongKey.Source && previous?.StableId == status.SongKey.StableId) return false;
        CurrentSongInfo.MyGoKey = status.SongKey;
        SendMessage(new LyricsIdentityChangedMessage());
        return true;
    }

    private async Task<OhMyGoMusicStatus?> ReadMyGoStatusAsync(SongInfo song, CancellationToken token)
    {
        try
        {
            var previous = CurrentOhMyGoMusicStatus;
            var status = await OhMyGoMusicClient.Shared.GetStatusAsync(_settingsService.AppSettings.GeneralSettings.OhMyGoMusicServer, token);
            if (status == null || !OhMyGoMusicClient.MatchesSong(status, song)) return null;
            await _appUIThreadProvider.RunAsync(() =>
            {
                if (token.IsCancellationRequested || !ReferenceEquals(song, CurrentSongInfo)) return;
                // 请求期间订阅可能已切到另一个同名版本，不能用迟到的响应覆盖新身份。
                if (!ReferenceEquals(previous, CurrentOhMyGoMusicStatus)) status = CurrentOhMyGoMusicStatus;
                else ApplyMyGoStatus(status);
            });
            return status;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Oh MyGo Music status unavailable; keep local lyrics.");
            return null;
        }
    }

    private async Task<OhMyGoMusicLyrics?> TryGetOhMyGoMusicLyricsAsync(OhMyGoMusicStatus status, CancellationToken token)
    {
        var serverAddress = _settingsService.AppSettings.GeneralSettings.OhMyGoMusicServer;
        try
        {
            var lyrics = await OhMyGoMusicClient.Shared.GetLyricsAsync(serverAddress, status.TrackId, token);
            if (lyrics?.TrackId != status.TrackId) return null;
            if (!string.IsNullOrEmpty(status.SongKey.StableId) &&
                !OhMyGoMusicClient.SameSongKey(lyrics.SongKey, status.SongKey)) return null;
            return lyrics;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not retrieve Oh MyGo Music lyrics; using the configured lyric search providers.");
            return null;
        }
    }
}
