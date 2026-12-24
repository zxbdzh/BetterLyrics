using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Models.Domain;

namespace BetterLyrics.Core.Models;

public struct NowPlayingPalette
{
    // 只用于识别跨曲迟到的调色板，不能把歌曲信息带入窗口配置。
    [System.Text.Json.Serialization.JsonIgnore]
    public SongInfo? SourceSong { get; init; }
    public AppColor SpectrumColor { get; set; }

    public AppColor NonCurrentLineFillColor { get; set; }

    public AppColor PlayedCurrentLineFillColor { get; set; }
    public AppColor UnplayedCurrentLineFillColor { get; set; }

    public AppColor PlayedTextStrokeColor { get; set; }
    public AppColor UnplayedTextStrokeColor { get; set; }

    public AppColor UnderlayColor { get; set; }

    public AppColor AccentColor1 { get; set; }
    public AppColor AccentColor2 { get; set; }
    public AppColor AccentColor3 { get; set; }
    public AppColor AccentColor4 { get; set; }

    public AppTheme ThemeType { get; set; }
}