using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 播放服务在同一把锁内驱动；歌词分页按播放位置静态换页，暂停留屏仍用单调时钟。
internal sealed class HaloPlaybackDisplay(DisplayEngine engine, HaloPixelBarSettings settings)
{
    private sealed record Cue(LyricsLine Line, Protocol.Layout? Layout, int? EndMs);
    private readonly List<Cue> _cues = [];
    private SongInfo? _song;
    private string Title => _song?.Title?.Trim() ?? "";
    private double DurationMs => _song?.DurationMs ?? 0;
    private int _index = -1;
    private double _furthestMs = double.NegativeInfinity;
    private string? _caption;
    private bool _showingPlayback;
    private long? _pausedAt;
    private double _progressAt = double.NaN;
    private Protocol.Layout? _fixedLayout;
    private int _pageCue = -1;
    private string? _pageSource;
    private HaloTextPage[] _pages = [];
    private double[] _pageStarts = [];
    private int _pageIndex;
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
                // 空行只确认已知长音结束，不用估算时长推断间奏。
                if (_cues.Count > 0 && line.StartMs > _cues[^1].Line.StartMs && _cues[^1].EndMs == null)
                    _cues[^1] = _cues[^1] with { EndMs = Math.Max(latestEnd, line.StartMs) };
                continue;
            }

            var overlaps = line.StartMs < latestEnd;
            if (line.SourceEndMs is int end) latestEnd = Math.Max(latestEnd, end);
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
                else if (singers.Count == 2)
                    layout = singers.IndexOf(line.AgentId) % 2 == 0 ? Protocol.Layout.Left : Protocol.Layout.Right;
            }
            _cues.Add(new Cue(line, layout, line.SourceEndMs > line.StartMs ? latestEnd : null));
        }
    }

    // 试调只选播放引擎能确认的片段，不能用相邻起点间距猜测空档。
    internal (int Start, int End)? FindClip(int scene, int clip, int duration)
    {
        if (_cues.Count == 0) return null;
        var opening = _cues[0].Line.StartMs;
        if (scene == 1 && clip == 0 && opening > 0) return (0, opening);
        if (scene == 0 && clip == 3 && opening >= 3000) return (opening - 3000, Math.Min(duration, opening + 1000));
        for (int i = 0; i < _cues.Count; i++)
        {
            var cue = _cues[i];
            int start = cue.Line.StartMs;
            bool last = i + 1 == _cues.Count;
            int next = last ? duration : _cues[i + 1].Line.StartMs;
            if (next <= start) continue;
            if (cue.EndMs is int end && next - end >= 6000)
            {
                if (scene == 1 && clip == (last ? 2 : 1)) return (end, next);
                if (!last && scene == 0 && clip == 3) return (next - 3000, Math.Min(duration, next + 1000));
                next = end;
            }
            if (scene != 0 || clip == 3) continue;
            var text = SelectedText(cue.Line);
            var multi = Protocol.DisplayWidth(text) > Protocol.LineCells || !Protocol.FitsSinglePacket(text);
            if (clip == 2 ? cue.Layout is Protocol.Layout.Left or Protocol.Layout.Right : multi == (clip == 1))
                return (start, next);
        }
        return null;
    }

    public void Reset()
    {
        _index = -1;
        _furthestMs = double.NegativeInfinity;
        _caption = null;
        _showingPlayback = false;
        _pausedAt = null;
        _progressAt = double.NaN;
        _pageCue = -1;

        _pageSource = null;
        _pages = [];
        _pageStarts = [];
        _pageIndex = 0;
        ShowingHome = false;
        engine.Reset();
    }

    public bool PreviewSpectrum(int style, long now)
    {
        if (!engine.PreviewSpectrum(style, now)) return false;
        // 预览结束时按当时进度选行，不能恢复旧页面或动画。
        Reset();
        return true;
    }

    public bool FreeForArt { get; private set; }

    public void Update(double positionMs, long now, bool playing, bool force = false, bool rewind = false,
        DateTime? localTime = null, bool locked = false)
    {
        FreeForArt = false;
        if (engine.TryRecoverScreen() && (playing || !_showingPlayback)) Reset();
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
        if (Custom) Home.SetPeriod(IsDay(settings.ClockHome, local.TimeOfDay));
        Home.PrioritizePlayback();
        ShowingHome = false;
        if (!playing)
        {
            if (_showingPlayback)
            {
                if (_pausedAt == null && engine.HoldLyric()) _pausedAt = now;
                if (_pausedAt is long since && now - since < settings.PauseReturnSeconds * 1000L) return;
            }
            if (Custom)
            {
                var theme = settings.ClockHome.At(local.TimeOfDay);
                var notice = Home.Desk.Timer == null ? Home.Notice(local, now, theme.Reminders, double.PositiveInfinity) : null;
                ShowingHome = notice == null;
                if (notice != null) ShowCaption(Home.Render(theme, local, now, notice: Home.WaitingText), Protocol.Layout.Left);
                else ShowHome(theme, local, now, IsDay(settings.ClockHome, local.TimeOfDay));
            }
            else ShowCaption("");
            return;
        }
        if (_pausedAt.HasValue || rewind) Reset();

        // 只把校准加到声画判断，不改播放器位置、计时或显示进度。
        _furthestMs = Math.Max(_furthestMs, positionMs + settings.SyncOffsetMs);
        while (_index + 1 < _cues.Count && _cues[_index + 1].Line.StartMs <= _furthestMs) _index++;
        int? next = _index + 1 < _cues.Count ? _cues[_index + 1].Line.StartMs : null;

        if (_index < 0)
        {
            if (_cues.Count == 0)
            {
                // 已经显示进度后，晚到的曲名只补在时间旁，不再从头播放标题。
                var opening = double.IsNaN(_progressAt) ? BuildOpening(double.PositiveInfinity) : [];
                if (opening.Length > 0 && positionMs < opening.Length * 2000L)
                    ShowCaption(opening[Math.Clamp((int)(positionMs / 2000), 0, opening.Length - 1)],
                        Protocol.Layout.Center, holdPlayback: true);
                else ShowProgress(local, now, positionMs, null,
                    DurationMs > 0 ? Math.Max(0, DurationMs - Math.Max(0, positionMs)) : 0,
                    instrumental: true, force);
                return;
            }
            var remaining = next!.Value - _furthestMs;
            if (settings.ShowCountdown && next >= 3000 && remaining <= 3000 && remaining > 0)
                ShowCaption(Countdown(remaining), Protocol.Layout.Center);
            else
                ShowCaption(OpeningText(next.Value, positionMs), Protocol.Layout.Center, holdPlayback: true);
            return;
        }

        var cue = _cues[_index];
        double? gapEnd = (double?)next ?? (DurationMs > 0 ? DurationMs : null);
        if (cue.EndMs is int end && gapEnd is double finish && finish - end >= 6000 &&
            _furthestMs >= end && _furthestMs < finish)
        {
            double remaining = next.HasValue ? next.Value - _furthestMs : double.PositiveInfinity;
            if (next.HasValue && settings.ShowCountdown && remaining <= 3000 && remaining > 0)
                ShowCaption(Countdown(remaining), Protocol.Layout.Center);
            else
            {
                var available = next.HasValue ? remaining - (settings.ShowCountdown ? 3000 : 0) : finish - _furthestMs;
                ShowProgress(local, now, positionMs, remaining, available, instrumental: false, force);
            }
            return;
        }

        var text = SelectedText(cue.Line);
        EnsurePages(cue, text, next);
        while (_pageIndex + 1 < _pageStarts.Length && _pageStarts[_pageIndex + 1] <= _furthestMs) _pageIndex++;
        var layout = settings.DuetAlignment ? cue.Layout : null;
        ShowCaption(_pages[_pageIndex].Text, layout ?? Protocol.Layout.Center, holdPlayback: true);
    }


    private void EnsurePages(Cue cue, string text, int? next)
    {
        if (_pageCue == _index && _pageSource == text) return;
        _pageCue = _index;
        _pageSource = text;
        var timed = ReferenceEquals(text, cue.Line.PrimaryText) && cue.Line.IsPrimaryHasRealSyllableInfo;
        var boundaries = timed ? cue.Line.PrimarySyllables.Where(s => s.Length > 1).Select(s => s.StartIndex).ToHashSet() : null;
        _pages = HaloLyricPages.Split(text, boundaries);
        if (_pages.Length == 0) _pages = [new(text, 0, text.Length)];
        _pageStarts = new double[_pages.Length];
        _pageStarts[0] = cue.Line.StartMs;
        // 可信结束时间之后可能是长间奏，最后一页不能被分配到无人唱的时段。
        var finish = next ?? (DurationMs > cue.Line.StartMs ? DurationMs : cue.EndMs ?? cue.Line.StartMs + 5000d);
        if (cue.EndMs is int end) finish = Math.Min(end, finish);
        var duration = Math.Max(0, finish - cue.Line.StartMs);
        var weights = _pages.Select(page => Math.Max(1, Protocol.DisplayWidth(page.Text))).ToArray();
        var total = weights.Sum();
        int consumed = weights[0];
        for (int i = 1; i < _pages.Length; i++)
        {
            var page = _pages[i];
            var timing = timed
                ? cue.Line.PrimaryChars.FirstOrDefault(c => c.StartIndex == page.StartIndex)
                    ?? cue.Line.PrimarySyllables.FirstOrDefault(word => word.StartIndex == page.StartIndex)
                : null;
            _pageStarts[i] = timing != null && timing.StartMs > _pageStarts[i - 1] && timing.StartMs < finish
                ? timing.StartMs : Math.Max(_pageStarts[i - 1], cue.Line.StartMs + duration * consumed / total);
            consumed += weights[i];
        }
        _pageIndex = 0;
    }

    private string SelectedText(LyricsLine line) => settings.LyricMode switch
    {
        1 when !string.IsNullOrWhiteSpace(line.SecondaryText) => line.SecondaryText,
        2 when !string.IsNullOrWhiteSpace(line.TertiaryText) => line.TertiaryText,
        _ => line.PrimaryText
    };


    private string OpeningText(double next, double positionMs)
    {
        var pages = BuildOpening(next);
        if (pages.Length == 0) return "";
        int index = Math.Max(0, (int)(positionMs / 2000));
        return pages[Math.Min(index, pages.Length - 1)];
    }

    private string[] BuildOpening(double next)
    {
        if (Title.Length == 0) return [];
        var artist = _song?.Artist?.Trim();
        var combined = string.IsNullOrWhiteSpace(artist) ? Title : $"{Title} - {artist}";
        if (Protocol.DisplayWidth(combined) <= Protocol.LineCells && Protocol.FitsSinglePacket(combined))
            return [combined];
        var pages = HaloLyricPages.Split(Title).Select(page => page.Text).ToList();
        if (pages.Count == 0) return [];
        double available = next - settings.SyncOffsetMs - (settings.ShowCountdown && next >= 3000 ? 3000 : 0);
        if (!string.IsNullOrWhiteSpace(artist) && available - pages.Count * 2000 >= 2000)
        {
            pages.Add(HaloLyricPages.FitPrefix(artist, ""));
            if (double.IsFinite(next)) pages.Add(HaloLyricPages.FitPrefix(Title, ""));
        }
        return pages.ToArray();
    }

    private static bool IsDay(HaloClockSettings clock, TimeSpan time) => clock.DayStart < clock.NightStart
        ? time >= clock.DayStart && time < clock.NightStart
        : time >= clock.DayStart || time < clock.NightStart;

    private static string Countdown(double remaining) => remaining > 2000 ? "3" : remaining > 1000 ? "2" : "1";

    private void ShowProgress(DateTime local, long now, double positionMs, double? remaining, double? available,
        bool instrumental, bool force)
    {
        var theme = Custom ? settings.ClockHome.At(local.TimeOfDay) : null;
        var notice = theme is not null
            ? Home.Notice(local, now, theme.Reminders, available ?? remaining ?? double.PositiveInfinity) : null;
        if (notice is not null)
        {
            ShowCaption(notice, Protocol.Layout.Left);
            return;
        }
        FreeForArt = true;
        // 100ms 服务采样下只在真实秒数变化时写屏；定位操作立即刷新。
        double shown = Math.Floor(Math.Max(0, positionMs) / 1000) * 1000;
        if (double.IsNaN(_progressAt) || shown != _progressAt || force) _progressAt = shown;
        var text = instrumental && Title.Length > 0
            ? HaloLyricPages.FitPrefix(Title, "  " + HaloClockHome.Stamp(_progressAt)) + "  " + HaloClockHome.Stamp(_progressAt)
            : HaloClockHome.Progress(local, _progressAt, DurationMs);
        ShowCaption(text, Protocol.Layout.Left, progress: true, holdPlayback: true);
    }

    internal void ShowHome(HaloClockTheme theme, DateTime local, long now, bool? dayPeriod = null)
    {
        var text = Home.Render(theme, local, now, dayPeriod);
        ShowCaption(text, Home.Layout);
    }


    internal void ShowCaption(string text, Protocol.Layout? fixedLayout = null, bool progress = false,
        bool holdPlayback = false)
    {
        if (!progress) _progressAt = double.NaN;
        if (text == _caption && fixedLayout == _fixedLayout && holdPlayback == _showingPlayback) return;
        _fixedLayout = fixedLayout;
        _caption = text;
        _showingPlayback = holdPlayback;
        if (text.Length == 0) engine.ShowClock();
        else engine.ShowText(text, fixedLayout ?? Protocol.Layout.Center, fixedLayout.HasValue || holdPlayback, holdPlayback);
    }
}
