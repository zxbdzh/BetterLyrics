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
    // 同一首歌会原地补全歌手和时长，不会再发切歌消息；保留引用，避免刷新元数据时重播歌词。
    private SongInfo? _song;
    private string Title => _song?.Title?.Trim() ?? "";
    private double DurationMs => _song?.DurationMs ?? 0;
    private int _index = -1;
    private double _furthestMs = double.NegativeInfinity;
    private string? _caption;
    private bool _showingLyric;
    private long? _pausedAt;
    private double _progressAt = double.NaN;
    private Protocol.Layout? _fixedLayout;
    public HaloClockHome Home { get; } = new();
    public bool ShowingHome { get; private set; }
    private bool Custom => settings.ClockHome is { Enabled: true, IsValid: true };

    public bool CanRun(HaloClockAction action) => action switch
    {
        HaloClockAction.Resume => engine.HasYielded,
        HaloClockAction.Auto => Custom && Home.Pinned && !engine.HasYielded,
        HaloClockAction.Pin => Custom && ShowingHome && Home.CanPin && !Home.Pinned && !engine.HasYielded,
        HaloClockAction.Next => Custom && ShowingHome && Home.CanAdvance && !engine.HasYielded,
        _ => false
    };

    public void Run(HaloClockAction action, long now)
    {
        if (!CanRun(action)) return;
        switch (action)
        {
            case HaloClockAction.Next: Home.Next(now); break;
            case HaloClockAction.Pin: Home.Pin(); break;
            case HaloClockAction.Auto: Home.Auto(); break;
            case HaloClockAction.Resume:
                if (engine.ResumeControl()) Reset();
                break;
        }
    }

    public void SetSong(SongInfo? song)
    {
        _song = song == SongInfoExtensions.Placeholder ? null : song;
        Home.ResetWaiting();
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
        _pausedAt = null;
        _progressAt = double.NaN;
        ShowingHome = false;
        engine.Reset();
    }

    public bool PreviewSpectrum(int style, long now)
    {
        if (!engine.PreviewSpectrum(style, now)) return false;
        // 到时按当时的歌曲和进度重新选行，不能恢复预览前的文字或动画。
        Reset();
        return true;
    }

    // 只有进度页可被模拟动画替换。开唱倒数、提醒、暂停和逐字歌词始终优先。
    public bool FreeForArt { get; private set; }

    public void Update(double positionMs, long now, bool playing, bool force = false, bool rewind = false,
        DateTime? localTime = null, bool locked = false)
    {
        FreeForArt = false;
        // 仅暂停留词沿用原计时。回钟时若写入前读错，必须清掉未发出的标题缓存再画一次。
        if (engine.TryRecoverScreen() && (playing || !_showingLyric)) Reset();
        if (locked)
        {
            Home.SetPending(0, 0);
            if (engine.EndPreview() && engine.CheckScreen() && _caption != "")
            {
                Reset();
                ShowCaption("");
            }
            return;
        }
        if (!engine.EndPreview(now) || !engine.CheckScreen()) return;
        var local = localTime ?? DateTime.Now;
        Home.PrioritizePlayback();
        ShowingHome = false;
        if (!playing)
        {
            // 从第一次暂停算起，调整秒数不重新计时；回到时钟后再调大也不回放旧词。
            if (_showingLyric)
            {
                if (_pausedAt == null && engine.HoldLyric()) _pausedAt = now;
                if (_pausedAt is long since && now - since < settings.PauseReturnSeconds * 1000L) return;
            }
            if (Custom)
            {
                var theme = settings.ClockHome.At(local.TimeOfDay);
                var notice = Home.Notice(local, now, theme.Reminders, double.PositiveInfinity);
                ShowingHome = notice == null;
                if (notice != null) ShowCaption(notice, Protocol.Layout.Left);
                else ShowHome(theme, local, now);
            }
            else ShowCaption("");
            return;
        }
        if (_pausedAt.HasValue || rewind) Reset();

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
            else if (_furthestMs < 2000 || Custom && next < 6000)
            {
                var title = Title;
                var artist = _song?.Artist;
                ShowCaption(title.Length == 0 || string.IsNullOrWhiteSpace(artist) ? title : $"{title} - {artist}");
            }
            else if (Custom) ShowProgress(local, now, force, remaining);
            else ShowCaption(next.HasValue && settings.ShowCountdown ? "前奏" : Title);
            return;
        }

        var cue = _cues[_index];
        if ((settings.ShowCountdown || Custom) && cue.EndMs is int end && _furthestMs >= end && next - end >= 6000)
        {
            if (settings.ShowCountdown && remaining <= 3000) ShowCaption(Countdown(remaining.Value));
            else if (Custom) ShowProgress(local, now, force, remaining);
            else ShowCaption("间奏");
            return;
        }
        if (_showingLyric && previous == _index && !force) return;
        _caption = null;
        _progressAt = double.NaN;
        _showingLyric = true;
        var line = cue.Line;
        var text = settings.LyricMode switch
        {
            1 when !string.IsNullOrWhiteSpace(line.SecondaryText) => line.SecondaryText,
            2 when !string.IsNullOrWhiteSpace(line.TertiaryText) => line.TertiaryText,
            _ => line.PrimaryText
        };
        var duration = next.HasValue ? next.Value - line.StartMs : Math.Max(DurationMs - line.StartMs, 5000);
        List<CharTiming>? timings = null;
        if (settings.LyricMode == 0 && line.IsPrimaryHasRealSyllableInfo && line.PrimaryChars.Count > 0)
            timings = line.PrimaryChars.Select(c => new CharTiming(c.Text, c.StartMs, c.DurationMs)).ToList();
        var layout = settings.DuetAlignment && Protocol.DisplayWidth(text) <= Math.Min(Protocol.LineCells, settings.ScrollThreshold)
            && Protocol.FitsSinglePacket(text) ? cue.Layout : null;
        engine.SendLyric(text, positionMs, duration, timings, 1, line.StartMs, rewind, layout);
    }

    private static string Countdown(double remaining) => remaining > 2000 ? "3" : remaining > 1000 ? "2" : "1";

    private void ShowProgress(DateTime local, long now, bool force, double? remaining)
    {
        var durationMs = DurationMs;
        var gapMs = remaining.HasValue ? remaining.Value - (settings.ShowCountdown ? 3000 : 0)
            : durationMs > 0 ? durationMs - _furthestMs : double.PositiveInfinity;
        var notice = Home.Notice(local, now, settings.ClockHome.At(local.TimeOfDay).Reminders, gapMs);
        if (notice != null)
        {
            ShowCaption(notice, Protocol.Layout.Left);
            return;
        }
        FreeForArt = true;
        // 按上次真正展示的位置限频；拖动时不等下一个五秒刻度，也不回放中间进度。
        if (double.IsNaN(_progressAt) || _furthestMs - _progressAt >= 5000 || force)
            _progressAt = _furthestMs;
        ShowCaption(HaloClockHome.Progress(local, _progressAt, durationMs), Protocol.Layout.Left, progress: true);
    }

    internal void ShowHome(HaloClockTheme theme, DateTime local, long now)
    {
        var text = Home.Render(theme, local, now);
        ShowCaption(text, Home.Layout);
    }

    internal void ShowCaption(string text, Protocol.Layout? fixedLayout = null, bool progress = false)
    {
        if (!progress) _progressAt = double.NaN;
        if (text == _caption && fixedLayout == _fixedLayout) return;
        _fixedLayout = fixedLayout;
        _caption = text;
        _showingLyric = false;
        if (text.Length == 0) engine.ShowClock();
        else engine.ShowText(text, fixedLayout ?? Protocol.Layout.Center, fixedLayout.HasValue);
    }
}
