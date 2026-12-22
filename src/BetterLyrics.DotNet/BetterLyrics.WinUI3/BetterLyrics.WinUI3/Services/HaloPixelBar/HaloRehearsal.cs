using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 仅复制显示引擎消费的值。没有播放器、文件路径、联网请求或可变的原歌词引用。
internal sealed record HaloRehearsal(SongInfo Song, LyricsData Data, int Duration, string[] Labels, int[] Starts)
{
    public static string Budget(string text)
    {
        var cells = Protocol.DisplayWidth(text);
        var bytes = Encoding.UTF8.GetByteCount(text);
        var risk = text.EnumerateRunes().Any(r => !r.IsBmp) || StringInfo.ParseCombiningCharacters(text).Length != text.Length;
        return $"{cells} / {Protocol.LineCells} 格 · {bytes} / {Protocol.TextByteBudget} 字节" +
            (cells > Protocol.LineCells || bytes > Protocol.TextByteBudget ? " · 超出一屏" : " · 可放入一屏") +
            (risk ? " · 组合字符或表情需核对字形" : "");
    }

    public static HaloRehearsal Instrumental() =>
        new(new() { Title = "纯音乐试排", DurationMs = 60000 }, new(), 60000, [], []);

    public static HaloRehearsal? Single(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 512 || text.Any(char.IsControl)) return null;
        List<LyricsLine> lines = [];
        var elements = StringInfo.GetTextElementEnumerator(text);
        var part = "";
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (!Fits(element)) return null;
            if (!Fits(part + element))
            {
                if (!string.IsNullOrWhiteSpace(part)) lines.Add(new() { StartMs = 4000 * lines.Count, PrimaryText = part });
                part = "";
            }
            part += element;
        }
        if (!string.IsNullOrWhiteSpace(part)) lines.Add(new() { StartMs = 4000 * lines.Count, PrimaryText = part });
        return Capture(new() { Title = "单行试排", DurationMs = lines.Count * 4000 }, new(lines));
        static bool Fits(string s) => Protocol.DisplayWidth(s) <= Protocol.LineCells && Protocol.FitsSinglePacket(s);
    }

    public static HaloRehearsal? Capture(SongInfo song, LyricsData? source)
    {
        if (source is not { IsPlaceholder: false, LyricsLines.Count: > 0 and <= 10000 }) return null;
        var lines = new List<LyricsLine>();
        foreach (var item in source.LyricsLines.OrderBy(line => line.StartMs))
        {
            if (item.StartMs is < 0 or > 86_400_000) continue;
            var copy = new LyricsLine
            {
                PrimaryText = item.PrimaryText, SecondaryText = item.SecondaryText, TertiaryText = item.TertiaryText,
                AgentId = item.AgentId, StartMs = item.StartMs, EndMs = item.EndMs, SourceEndMs = item.SourceEndMs,
                IsPrimaryHasRealSyllableInfo = item.IsPrimaryHasRealSyllableInfo
            };
            foreach (var c in item.PrimaryChars)
                copy.PrimaryChars.Add(new() { Text = c.Text, StartIndex = c.StartIndex, StartMs = c.StartMs, EndMs = c.EndMs });
            lines.Add(copy);
        }
        if (!lines.Any(l => !string.IsNullOrWhiteSpace(l.PrimaryText))) return null;
        int ms = double.IsFinite(song.DurationMs) && song.DurationMs > lines[^1].StartMs && song.DurationMs <= 86_400_000
            ? (int)Math.Ceiling(song.DurationMs) : lines[^1].StartMs + 5000;
        string Label(LyricsLine l)
        {
            var time = l.StartMs / 1000;
            var longLine = !Protocol.FitsSinglePacket(l.PrimaryText) || Protocol.DisplayWidth(l.PrimaryText) > Protocol.LineCells;
            return $"{time / 60:00}:{time % 60:00}  " + (longLine ? "长句 · " : "") +
                (string.IsNullOrWhiteSpace(l.AgentId) ? "" : "分唱 · ") + (string.IsNullOrWhiteSpace(l.PrimaryText) ? "间奏" : l.PrimaryText);
        }
        return new(new() { Title = song.Title, Artist = song.Artist, DurationMs = ms }, new(lines), ms,
            lines.Select(Label).ToArray(), lines.Select(line => line.StartMs).ToArray());
    }
}
