using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 按歌词时间轴取色，不受渲染帧率影响。场景编排只渲染到模拟器。
internal readonly record struct HaloCue(int Ms, AppColor Color);
internal sealed record HaloScore(HaloRhythmSettings Rhythm, bool Smooth, HaloCue[] Cues, int Transition, int Gap)
{
    private static AppColor Rgb(int r, int g, int b) => new(255, (byte)r, (byte)g, (byte)b);
    public static HaloRhythmSettings Preset(int id) => id switch
    {
        1 => new() { Style = 0, Response = 2, Sensitivity = -5, UseAccent = true,
            Accent = Rgb(232, 128, 81), Bass = Rgb(212, 63, 103), Treble = Rgb(255, 214, 132) },
        2 => new() { Style = 2, Sensitivity = 4, UseAccent = true,
            Accent = Rgb(125, 80, 242), Bass = Rgb(255, 42, 111), Treble = Rgb(56, 211, 226) },
        3 => new() { Style = 3, Response = 1, Sensitivity = -3, UseAccent = true,
            Accent = Rgb(25, 153, 176), Bass = Rgb(46, 67, 203), Treble = Rgb(130, 251, 199) },
        4 => new() { Style = 1, Response = 2, Sensitivity = -9 },
        _ => new()
    };

    // 未知曲目不命中缓存；不保存歌名、路径、歌词及封面内容。
    public static string? Key(SongInfo? song)
    {
        if (song == null || string.IsNullOrWhiteSpace(song.Title)) return null;
        var data = new StringBuilder();
        foreach (var value in new[] { song.PlayerId, song.SongId, song.Title, song.Artist, song.Album })
        {
            var part = value?.Trim() ?? "";
            data.Append(part.Length).Append(':').Append(part);
        }
        if (string.IsNullOrWhiteSpace(song.SongId))
        {
            if (!double.IsFinite(song.DurationMs) || song.DurationMs <= 0) return null;
            data.Append(Math.Round(song.DurationMs));
        }
        return "HaloSong1_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToString())));
    }

    public static AppColor Blend(AppColor a, AppColor b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        int Step(int x, int y) => (int)Math.Round(x + (y - x) * t);
        return Rgb(Step(a.R, b.R), Step(a.G, b.G), Step(a.B, b.B));
    }

    public static AppColor At(IReadOnlyList<HaloCue> cues, int ms, int transition, AppColor initial)
    {
        var last = initial;
        var target = last;
        int start = 0;
        int fade = transition switch { 1 => 500, 2 => 2000, _ => 0 };
        AppColor Color(int time) => fade == 0 ? target : Blend(last, target, (time - start) / (double)fade);
        foreach (var cue in cues)
        {
            if (cue.Ms > ms) break;
            last = Color(cue.Ms);
            target = cue.Color;
            start = cue.Ms;
        }
        return Color(ms);
    }

    public static bool Usable(AppColor color) => color.A > 0 && Math.Max(color.R, Math.Max(color.G, color.B)) >= 32;
    private bool Valid() => Rhythm != null && Enum.IsDefined(Rhythm.WindowColor) &&
        (!Rhythm.UseAccent || Rhythm.WindowColor == HaloWindowColor.None) && Cues is { Length: <= 16 } && Gap is >= 0 and <= 3 && Transition is >= 0 and <= 2 &&
        Cues.All(c => c.Ms is >= 0 and < 86400000 && Usable(c.Color)) &&
        Cues.Zip(Cues.Skip(1), (a, b) => a.Ms < b.Ms).All(ok => ok);
    public string Encode() => Valid() ? JsonSerializer.Serialize(this, HaloScoreJson.Default.HaloScore) : throw new ArgumentException();
    public static HaloScore? Decode(string? raw)
    {
        if (raw is not { Length: > 0 and <= 3900 }) return null;
        try
        {
            var score = JsonSerializer.Deserialize(raw, HaloScoreJson.Default.HaloScore);
            return score?.Valid() == true ? score : null;
        }
        catch (JsonException) { return null; }
    }
}

[JsonSerializable(typeof(HaloScore))]
internal partial class HaloScoreJson : JsonSerializerContext { }
