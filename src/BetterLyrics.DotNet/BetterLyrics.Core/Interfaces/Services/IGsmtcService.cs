// 2025/6/23 by Zhe Fang

using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Entities;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Core.Models.Http;
using BetterLyrics.Core.Models.Settings;
using System.ComponentModel;

namespace BetterLyrics.Core.Interfaces.Services;

/// <summary>
/// Interface for GlobalSystemMediaTransportControlsSession Service
/// </summary>
public interface IGsmtcService : INotifyPropertyChanged
{
    MediaSourceProviderInfo? CurrentMediaSourceProviderInfo { get; }
    bool IsExternalSourceActive { get; }

    bool IsScrobbled { get; }
    TimeSpan ScrobbledDuration { get; }
    TimeSpan TargetScrobbledDuration { get; }

    bool CurrentIsPlaying { get; }
    SongInfo CurrentSongInfo { get; }

    /// <summary>
    /// 播放器上报的原始歌曲信息（未经字段纠正规则处理）。
    /// </summary>
    SongInfo? CurrentRawSongInfo { get; }

    bool IsCurrentSongPending { get; }
    SessionPlaybackStatus CurrentPlaybackStatus { get; }
    TimeSpan CurrentPosition { get; }
    LyricsData? CurrentLyricsData { get; }

    byte[]? AlbumArtBytes { get; }

    /// <summary>
    /// 封面来源的原始字节（未降采样），用于显示原始尺寸与导出。
    /// </summary>
    byte[]? OriginalAlbumArtBytes { get; }

    LyricsCacheItem? CurrentLyricsSearchResult { get; }
    OhMyGoMusicStatus? CurrentOhMyGoMusicStatus { get; }
    Task PlayAsync();
    Task PauseAsync();
    Task StopAsync();
    Task PreviousAsync();
    Task NextAsync();
    Task ChangePositionAsync(double seconds);
    Task ChangeLyricsLineAsync(int index);
    Task WriteCurrentOhMyGoMusicLyricsAsync(OhMyGoMusicStatus? expected, SongInfo song, OhMyGoMusicLyrics lyrics, CancellationToken token = default);

    void UpdateLyrics();

    Task<NowPlayingPalette> CalculateAlbumArtThemeColorsAsync(LyricsWindowStatus lyricsWindowStatus,
        AppColor backdropAccentColor, CancellationToken token = default);

    Task<List<AppColor>> GetAlbumArtAccentColorsAsync(PaletteGeneratorType paletteGeneratorType, bool isDark,
        CancellationToken token = default);
}
