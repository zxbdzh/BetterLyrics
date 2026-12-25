using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 播放服务在同一把锁内驱动；歌词效果只跟随播放位置，暂停留屏仍用单调时钟。
internal sealed class HaloPlaybackDisplay(DisplayEngine engine, HaloPixelBarSettings settings)
{
    internal const int RefreshMs = 100;
    // 给定时器调度和写屏锁留 25ms 余量；真正换句时仍直接取新句，绝不补播上一句。
    private const int TailWindowMs = RefreshMs + 25;
    private sealed record Cue(LyricsLine Line, Protocol.Layout? Layout, int? EndMs);
    private readonly List<Cue> _cues = [];
    private SongInfo? _song;
    private string Title => _song?.Title?.Trim() ?? "";
    private double DurationMs => _song?.DurationMs ?? 0;
    private int _index = -1;
    private double _furthestMs = double.NegativeInfinity;
    private string? _caption;
    private bool _showingPlayback;
    private bool _following = true;
    private long? _pausedAt;
    private double _progressAt = double.NaN;
    private int? _instrumentalStartMs;
    private Protocol.Layout? _fixedLayout;
    private int _pageCue = -1;
    private string? _pageSource;
    private HaloTextPage[] _pages = [];
    private double[] _pageStarts = [];
    private int _pageIndex;
    private double _lineEndMs;
    private int _lineCompensationMs;
    public HaloClockHome Home { get; } = new();
    internal HaloBoard Board => field ??= new(Home);
    public bool ShowingHome { get; private set; }
    private bool Custom => settings.ClockHome is { Enabled: true, IsValid: true };

    public bool CanRun(HaloClockAction action) => action switch
    {
        HaloClockAction.Resume => engine.HasYielded,
        HaloClockAction.Auto when Board.Active != null => !engine.HasYielded && Board.Pinned,
        HaloClockAction.Pin when Board.Active != null => !engine.HasYielded && Board.CanPin,
        HaloClockAction.Next when Board.Active != null => !engine.HasYielded && Board.CanAdvance,
        HaloClockAction.Auto => Custom && Home.Pinned && !engine.HasYielded,
        HaloClockAction.Pin => Custom && ShowingHome && Home.CanPin && !Home.Pinned && !engine.HasYielded,
        HaloClockAction.Next => Custom && ShowingHome && Home.CanAdvance && !engine.HasYielded,
        _ => false
    };

    public void Run(HaloClockAction action, long now)
    {
        if (!CanRun(action)) return;
        if (Board.Active != null && action != HaloClockAction.Resume)
        {
            Board.Run(action);
            return;
        }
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
        if (settings.ScreenFollowPlayback) Board.Seek();
        _song = song == SongInfoExtensions.Placeholder ? null : song;

        if (settings.ScreenFollowPlayback) Home.ResetWaiting();
        SetLyrics(null);
    }

    private static bool IsGroup(string agent) => agent == "v1000" ||
        agent.Contains("group", StringComparison.OrdinalIgnoreCase);

    public void SetLyrics(LyricsData? data)
    {
        if (settings.ScreenFollowPlayback) Reset();
        _cues.Clear();
        if (data is not { IsPlaceholder: false, IsMarkedAsPureMusic: false, LyricsLines.Count: > 0 }) return;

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

    // CPU 第一次只能建立基线。只为可信空档提前一个采样周期取数，拖进空档时允许暂时没有读数。
    internal HaloScene? SamplingScene(DateTime local, double position, bool playing, bool rewind = false)
    {
        if (!playing || !settings.ScreenFollowPlayback)
            return Custom ? IsDay(settings.ClockHome, local.TimeOfDay) ? HaloScene.Day : HaloScene.Night : null;
        if (_cues.Count == 0) return HaloScene.Instrumental;
        if (Board.Get(HaloScene.Gap) == null) return null;
        double at = position + settings.SyncOffsetMs;
        for (int i = rewind ? 0 : Math.Max(_index, 0); i < _cues.Count && _cues[i].Line.StartMs <= at + 5500; i++)
        {
            if (_cues[i].EndMs is not int end || end > at + 5500) continue;
            bool last = i + 1 == _cues.Count;
            var finish = last ? DurationMs : _cues[i + 1].Line.StartMs;
            if (finish - end >= 6000 && at < finish - (!last && settings.ShowCountdown ? 3000 : 0)) return HaloScene.Gap;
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
        _instrumentalStartMs = null;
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
        var local = localTime ?? DateTime.Now;
        Board.StartFrame(IsDay(settings.ClockHome, local.TimeOfDay));
        if (locked)
        {
            Home.ResetWaiting();
            if (engine.EndPreview() && engine.CheckScreen() && _caption != "")
            {
                Reset();
                ShowCaption("");
            }
            return;
        }
        if (!engine.EndPreview(now) || !engine.CheckScreen()) return;
        if (Custom) Home.SetPeriod(IsDay(settings.ClockHome, local.TimeOfDay));
        // 只切换屏幕内容，不伪造暂停。开关变化时丢弃旧歌词和留屏期限，保留时钟轮播位置。
        if (_following != settings.ScreenFollowPlayback)
        {
            _following = settings.ScreenFollowPlayback;
            Board.Seek();
            Home.InterruptNotice();
            Reset();
        }
        ShowingHome = false;
        if (!_following || !playing)
        {
            if (_following && _showingPlayback)
            {
                if (_pausedAt == null && engine.HoldLyric()) _pausedAt = now;
                if (_pausedAt is long since && now - since < settings.PauseReturnSeconds * 1000L) return;
            }
            if (Custom)
            {
                var theme = settings.ClockHome.At(local.TimeOfDay);
                var notice = Home.Desk.Timer == null ? Home.Notice(local, now, theme.Reminders, double.PositiveInfinity) : null;
                ShowingHome = notice == null;
                ShowHome(theme, local, now, IsDay(settings.ClockHome, local.TimeOfDay), notice != null ? Home.WaitingText : null);
            }
            else ShowCaption("");
            return;
        }
        Home.PrioritizePlayback();
        if (rewind) { Board.Seek(); Home.InterruptNotice(); }
        if (_pausedAt.HasValue || rewind) Reset();

        // 只把校准加到声画判断，不改播放器位置、计时或显示进度。
        _furthestMs = Math.Max(_furthestMs, positionMs + settings.SyncOffsetMs);
        while (_index + 1 < _cues.Count && _cues[_index + 1].Line.StartMs <= _furthestMs) _index++;
        int? next = _index + 1 < _cues.Count ? _cues[_index + 1].Line.StartMs : null;

        if (_index < 0)
        {
            if (_cues.Count == 0)
            {
                // 首次进入进度时固定轮播起点，晚到的曲名或歌手不能重播片头或推迟换页。
                if (_instrumentalStartMs == null)
                {
                    var opening = BuildOpening(double.PositiveInfinity);
                    if (opening.Length > 0 && positionMs < opening.Length * 2000L)
                    {
                        ShowCaption(opening[Math.Clamp((int)(positionMs / 2000), 0, opening.Length - 1)],
                            Protocol.Layout.Center, holdPlayback: true);
                        return;
                    }
                    _instrumentalStartMs = opening.Length * 2000;
                }
                ShowProgress(local, now, positionMs, positionMs - _instrumentalStartMs.Value,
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
                ShowProgress(local, now, positionMs, _furthestMs - end, available, instrumental: false, force);
            }
            return;
        }

        var text = SelectedText(cue.Line);
        EnsurePages(cue, text, next);
        if (settings.AlternateSplit && _pages.Length > 1)
        {
            // 短句要能看完一轮；唱完后停住，不能在普通句间反复翻页。
            double duration = Math.Max(1, _lineEndMs - cue.Line.StartMs);
            var interval = Math.Min(Math.Max(1000, settings.AlternateInterval), duration / _pages.Length);
            var elapsed = Math.Min(_furthestMs - cue.Line.StartMs, duration - 1);
            _pageIndex = (int)(elapsed / interval) % _pages.Length;
        }
        else if ((settings.AutoScroll || settings.Typewriter) && _lineEndMs - _furthestMs <= TailWindowMs)
        {
            // 最后一帧必须能看到句尾，不能让逐字延迟把末字推到下一句。
            _pageIndex = _pages.Length - 1;
        }
        else
        {
            var at = _furthestMs + _lineCompensationMs;
            while (_pageIndex + 1 < _pageStarts.Length && _pageStarts[_pageIndex + 1] <= at) _pageIndex++;
        }
        var layout = settings.DuetAlignment ? cue.Layout : null;
        layout ??= settings.TextAlignment switch { 1 => Protocol.Layout.Left, 2 => Protocol.Layout.Right, _ => Protocol.Layout.Center };
        ShowCaption(_pages[_pageIndex].Text, layout, holdPlayback: true);
    }

    private void EnsurePages(Cue cue, string text, int? next)
    {
        if (_pageCue == _index && _pageSource == text) return;
        _pageCue = _index;
        _pageSource = text;
        var timed = ReferenceEquals(text, cue.Line.PrimaryText) && cue.Line.IsPrimaryHasRealSyllableInfo;
        var boundaries = timed ? cue.Line.PrimarySyllables.Where(s => s.Length > 1).Select(s => s.StartIndex).ToHashSet() : null;
        int threshold = Math.Clamp(settings.ScrollThreshold, 4, Protocol.LineCells);
        bool longLine = Protocol.DisplayWidth(text) > threshold || !Protocol.FitsSinglePacket(text);
        _pages = settings.AutoScroll && longLine ? HaloLyricPages.Scroll(text, threshold)
            : settings.AlternateSplit && longLine ? HaloLyricPages.Alternate(text, boundaries)
            : HaloLyricPages.Split(text, boundaries);
        if (_pages.Length == 0) _pages = [new(text, 0, text.Length)];
        _pageStarts = new double[_pages.Length];
        _pageStarts[0] = cue.Line.StartMs;
        // 可信结束时间之后可能是长间奏，最后一页不能被分配到无人唱的时段。
        var finish = next ?? (DurationMs > cue.Line.StartMs ? DurationMs : cue.EndMs ?? cue.Line.StartMs + 5000d);
        if (cue.EndMs is int end) finish = Math.Min(end, finish);
        _lineEndMs = finish;
        _pageIndex = 0;
        if (settings.AlternateSplit) return;
        var duration = Math.Max(0, finish - cue.Line.StartMs);
        var line = cue.Line;
        if (timed && (_pages.Length > 1 || settings.Typewriter && settings.TypewriterSync) && line.PrimaryChars.Count == 0)
        {
            // 只展开本行的音节，不能改写播放器或桌面歌词共享的原始数据。
            line = new LyricsLine { PrimaryText = line.PrimaryText, PrimarySyllables = line.PrimarySyllables };
            line.RebuildPrimaryChars();
        }
        var synced = timed && line.PrimaryChars.Count > 0 && (settings.AutoScroll || settings.Typewriter && settings.TypewriterSync);
        _lineCompensationMs = synced ? settings.LatencyCompMs : 0;
        if (settings.AutoScroll)
        {
            // 有逐字时间就让正在唱的字进入窗口右端；只有整行时间时均匀滚到最后一窗。
            int c = 0;
            var chars = line.PrimaryChars;
            for (int i = 1; i < _pages.Length; i++)
            {
                while (c < chars.Count && chars[c].StartIndex < _pages[i - 1].EndIndex) c++;
                var at = synced && c < chars.Count && chars[c].StartMs < finish ? chars[c].StartMs
                    : cue.Line.StartMs + duration * i / _pages.Length;
                _pageStarts[i] = Math.Max(_pageStarts[i - 1], at);
            }
            return;
        }
        var weights = _pages.Select(page => Math.Max(1, Protocol.DisplayWidth(page.Text))).ToArray();
        var total = weights.Sum();
        int consumed = weights[0];
        for (int i = 1; i < _pages.Length; i++)
        {
            var page = _pages[i];
            // 关闭逐字同步只改变页内出字节奏，换页仍尊重真实唱词的起点。
            var timing = timed
                ? line.PrimaryChars.FirstOrDefault(c => c.StartIndex == page.StartIndex)
                    ?? line.PrimarySyllables.FirstOrDefault(word => word.StartIndex == page.StartIndex)
                : null;
            _pageStarts[i] = timing != null && timing.StartMs > _pageStarts[i - 1] && timing.StartMs < finish
                ? timing.StartMs : Math.Max(_pageStarts[i - 1], cue.Line.StartMs + duration * consumed / total);
            consumed += weights[i];
        }
        if (settings.Typewriter) RevealLetters(line, synced);
    }

    private void RevealLetters(LyricsLine line, bool timed)
    {
        var frames = new List<HaloTextPage>();
        var starts = new List<double>();
        int c = 0;
        for (int i = 0; i < _pages.Length; i++)
        {
            var page = _pages[i];
            var offsets = StringInfo.ParseCombiningCharacters(page.Text);
            double start = _pageStarts[i], end = i + 1 < _pages.Length ? _pageStarts[i + 1] : _lineEndMs;
            var step = Math.Min(settings.TypewriterSpeed, (end - start) / offsets.Length);
            for (int j = 0; j < offsets.Length; j++)
            {
                var index = page.StartIndex + offsets[j];
                while (c < line.PrimaryChars.Count && line.PrimaryChars[c].StartIndex < index) c++;
                var at = start + step * j;
                if (timed && c < line.PrimaryChars.Count && line.PrimaryChars[c].StartIndex == index &&
                    line.PrimaryChars[c].StartMs >= start && line.PrimaryChars[c].StartMs < end)
                    at = line.PrimaryChars[c].StartMs;
                int length = j + 1 < offsets.Length ? offsets[j + 1] : page.Text.Length;
                frames.Add(page with { Text = page.Text[..length] });
                starts.Add(starts.Count == 0 ? at : Math.Max(starts[^1], at));
            }
        }
        _pages = frames.ToArray();
        _pageStarts = starts.ToArray();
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

    private void ShowProgress(DateTime local, long now, double positionMs, double offset, double available,
        bool instrumental, bool force)
    {
        var theme = settings.ClockHome.At(local.TimeOfDay);
        var scene = instrumental ? HaloScene.Instrumental : HaloScene.Gap;
        var notice = Home.Notice(local, now, theme.Reminders, available);
        if (Board.Get(scene) is { } row)
        {
            var line = Board.Render(scene, local, now, notice == null ? null : Home.WaitingText, _song, positionMs, offset,
                instrumental && DurationMs <= 0 ? double.PositiveInfinity : available, _index);
            if (line.Length > 0)
            {
                _progressAt = positionMs;
                var layout = HaloLayout.IsCenteredMusic(row) ? Protocol.Layout.Center : Protocol.Layout.Left;
                ShowCaption(line, layout, progress: true, holdPlayback: notice == null);
                return;
            }
        }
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

    internal void ShowHome(HaloClockTheme theme, DateTime local, long now, bool? dayPeriod = null, string? notice = null)
    {
        if (dayPeriod is bool day && Home.Desk.Timer == null)
        {
            var scene = day ? HaloScene.Day : HaloScene.Night;
            if (Board.Get(scene) != null)
            {
                var line = Board.Render(scene, local, now, notice);
                ShowCaption(line.Length > 0 ? line : local.ToString("HH:mm", CultureInfo.InvariantCulture), Protocol.Layout.Left);
                return;
            }
        }
        if (Home.Desk.Timer != null)
        {
            Board.PauseClock(now);
            Home.InterruptNotice();
        }
        var text = Home.Render(theme, local, now, dayPeriod, notice);
        ShowCaption(text, Home.Layout);
    }

    internal void ShowCaption(string text, Protocol.Layout? fixedLayout = null, bool progress = false,
        bool holdPlayback = false)
    {
        // 居中的进度行也能借列显示提醒，不能因对齐方式中断它。
        if (!progress)
        {
            _progressAt = double.NaN;
            if (fixedLayout == Protocol.Layout.Center || holdPlayback) Home.InterruptNotice();
        }
        if (text == _caption && fixedLayout == _fixedLayout && holdPlayback == _showingPlayback) return;
        _fixedLayout = fixedLayout;
        _caption = text;
        _showingPlayback = holdPlayback;
        if (text.Length == 0) engine.ShowClock();
        else engine.ShowText(text, fixedLayout ?? Protocol.Layout.Center, fixedLayout.HasValue || holdPlayback, holdPlayback);
    }
}
