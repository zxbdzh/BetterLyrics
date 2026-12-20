using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 由播放服务在同一把锁内驱动。歌词取播放进度，暂停保留时间取单调时钟。
internal sealed class HaloPlaybackDisplay(DisplayEngine engine, HaloPixelBarSettings settings)
{
    private sealed record Cue(LyricsLine Line, Protocol.Layout? Layout, int? EndMs);

    private readonly List<Cue> _cues = [];
    private string _title = "";
    private string _heading = "";
    private double _durationMs;
    private int _index = -1;
    private double _furthestMs = double.NegativeInfinity;
    private string? _caption;
    private bool _showingLyric;
    private long? _holdUntil;

    public void SetSong(SongInfo? song)
    {
        _title = song == SongInfoExtensions.Placeholder ? "" : song?.Title?.Trim() ?? "";
        _heading = _title.Length == 0 || string.IsNullOrWhiteSpace(song?.Artist)
            ? _title : $"{_title} - {song.Artist}";
        _durationMs = song?.DurationMs ?? 0;
        SetLyrics(null);
    }

    private static bool IsGroup(string agent) => agent == "v1000" ||
        agent.Contains("group", StringComparison.OrdinalIgnoreCase);

    public void SetLyrics(LyricsData? data)
    {
        Reset();
        _cues.Clear();
        if (data is not { IsPlaceholder: false, LyricsLines.Count: > 0 }) return;

        var lines = data.LyricsLines.OrderBy(line => line.StartMs).ToArray();
        var singers = lines.Where(l => !string.IsNullOrWhiteSpace(l.PrimaryText))
            .Select(l => l.AgentId).Where(id => !string.IsNullOrWhiteSpace(id) && !IsGroup(id))
            .Distinct().ToList();
        var latestEnd = int.MinValue;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.PrimaryText))
            {
                // 带时间的空行可标出间奏，但不能截短已知的长音。
                if (_cues.Count > 0 && line.StartMs > _cues[^1].Line.StartMs && _cues[^1].EndMs == null)
                    _cues[^1] = _cues[^1] with { EndMs = Math.Max(latestEnd, line.StartMs) };
                continue;
            }

            var overlaps = line.StartMs < latestEnd;
            if (line.SourceEndMs is int end) latestEnd = Math.Max(latestEnd, end);
            // 同时起唱时只显示主句，间奏要等所有声部结束。
            if (_cues.Count > 0 && line.StartMs == _cues[^1].Line.StartMs)
            {
                var previous = _cues[^1];
                _cues[^1] = previous with
                {
                    Layout = Protocol.Layout.Center,
                    EndMs = previous.EndMs != null && line.SourceEndMs != null ? latestEnd : null
                };
                continue;
            }
            Protocol.Layout? layout = null;
            if (!string.IsNullOrWhiteSpace(line.AgentId))
            {
                if (IsGroup(line.AgentId) || overlaps) layout = Protocol.Layout.Center;
                else if (singers.Count >= 2)
                    layout = singers.IndexOf(line.AgentId) % 2 == 0 ? Protocol.Layout.Left : Protocol.Layout.Right;
            }
            _cues.Add(new Cue(line, layout, line.SourceEndMs > line.StartMs ? latestEnd : null));
        }
    }

    public void Reset()
    {
        _index = -1;
        _furthestMs = double.NegativeInfinity;
        _caption = null;
        _showingLyric = false;
        _holdUntil = null;
        engine.Reset();
    }

    public bool PreviewSpectrum(int style, long now)
    {
        if (!engine.PreviewSpectrum(style, now)) return false;
        // 到时按当时的歌曲和进度重新选行，不能恢复预览前的文字或动画。
        Reset();
        return true;
    }
    public void Update(double positionMs, long now, bool playing, bool force = false, bool rewind = false)
    {
        if (!engine.EndPreview(now)) return;
        if (!playing)
        {
            if (_showingLyric && _holdUntil == null)
            {
                engine.HoldLyric();
                _holdUntil = now + 10_000;
            }
            if (_holdUntil > now) return;
            ShowCaption("");
            return;
        }
        if (_holdUntil.HasValue || rewind) Reset();

        // 进度小幅回校时，已唱过的行和倒数都不能倒放。逐字校时仍用实际位置。
        _furthestMs = Math.Max(_furthestMs, positionMs);
        var previous = _index;
        while (_index + 1 < _cues.Count && _cues[_index + 1].Line.StartMs <= _furthestMs) _index++;
        var next = _index + 1 < _cues.Count ? _cues[_index + 1].Line.StartMs : (int?)null;
        var remaining = next - _furthestMs;
        if (_index < 0)
        {
            if (settings.ShowCountdown && next >= 3000 && remaining <= 3000)
                ShowCaption(Countdown(remaining.Value));
            else if (_furthestMs < 2000) ShowCaption(_heading);
            else ShowCaption(next.HasValue && settings.ShowCountdown ? "前奏" : _title);
            return;
        }

        var cue = _cues[_index];
        if (settings.ShowCountdown && cue.EndMs is int end && _furthestMs >= end && next - end >= 6000)
        {
            ShowCaption(remaining <= 3000 ? Countdown(remaining.Value) : "间奏");
            return;
        }
        if (_showingLyric && previous == _index && !force) return;
        _caption = null;
        _showingLyric = true;
        var line = cue.Line;
        var text = settings.LyricMode switch
        {
            1 when !string.IsNullOrWhiteSpace(line.SecondaryText) => line.SecondaryText,
            2 when !string.IsNullOrWhiteSpace(line.TertiaryText) => line.TertiaryText,
            _ => line.PrimaryText
        };
        var duration = next.HasValue ? next.Value - line.StartMs : Math.Max(_durationMs - line.StartMs, 5000);
        List<CharTiming>? timings = null;
        if (settings.LyricMode == 0 && line.IsPrimaryHasRealSyllableInfo && line.PrimaryChars.Count > 0)
            timings = line.PrimaryChars.Select(c => new CharTiming(c.Text, c.StartMs, c.DurationMs)).ToList();
        var layout = settings.DuetAlignment && Protocol.DisplayWidth(text) <= Math.Min(32, settings.ScrollThreshold)
            && Protocol.FitsSinglePacket(text) ? cue.Layout : null;
        engine.SendLyric(text, positionMs, duration, timings, 1, line.StartMs, rewind, layout);
    }

    private static string Countdown(double remaining) => remaining > 2000 ? "3" : remaining > 1000 ? "2" : "1";

    private void ShowCaption(string text)
    {
        if (text == _caption) return;
        _caption = text;
        _showingLyric = false;
        if (text.Length == 0) engine.ShowClock();
        else engine.ShowText(text, Protocol.Layout.Center);
    }
}
