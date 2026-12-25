using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Globalization;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 每个显示器拥有自己的游标。方案只保存排版，试调、托盘操作和各组的读数都不写回方案。
internal sealed class HaloBoard(HaloClockHome home)
{
    private readonly HaloLayoutPlayer[] _players = [new(), new(), new(), new()];
    private readonly HaloClockTheme?[] _sources = new HaloClockTheme?[4];
    private readonly int[] _targets = [-1, -1, -1, -1];
    private int _gap = -1;
    private long? _clockStart;
    private bool? _day;
    private HaloScene? _menuScene;
    private object _menuKey = new();
    private HaloLayouts _layouts = new();
    private bool _sharePhase;
    private bool _sample;
    private string[] _phrases = [];
    private HaloBoardFeed? _external;
    private readonly bool[] _herdr = new bool[4];
    internal bool ReadsHerdr(HaloScene scene) => _herdr[(int)scene];
    internal HaloScene? Active { get; private set; }
    internal HaloRow? Row => Active is { } scene ? _layouts.Get(scene) : null;
    internal int? VisibleItem(int column) => Active is { } scene ? _players[(int)scene].VisibleItem(column) : null;
    internal bool LivePreview { get; set; }
    internal (int Column, int Item)? PreviewItem { get; set; }
    internal int Target => Active is { } scene ? _targets[(int)scene] : -1;
    internal bool Pinned => Active is { } scene && Target >= 0 && _players[(int)scene].Pinned(Target);
    internal bool CanAdvance => Active is { } scene && Target >= 0 && _players[(int)scene].CanAdvance(Target);
    internal bool CanPin => Active is { } scene && Target >= 0 && _players[(int)scene].CanPin(Target);
    internal object MenuKey
    {
        get
        {
            if (_menuScene != Active) { _menuScene = Active; _menuKey = new(); }
            return _menuKey;
        }
    }
    internal HaloRow? Get(HaloScene scene) => _layouts.Get(scene);
    internal HaloClockTheme? Sources(HaloScene scene) => _sources[(int)scene];

    internal void Configure(HaloProfile profile, bool sample = false)
    {
        _sample = sample;
        _external = null;
        _sharePhase = profile.SharePhase;
        _phrases = HaloClockHome.Lines(profile.Phrases);
        _menuKey = new();
        foreach (var scene in Enum.GetValues<HaloScene>())
        {
            var row = profile.Layouts.Get(scene);
            _herdr[(int)scene] = row?.Columns.Any(c => c.Items.Any(item =>
                item.Part == HaloPart.Waiting || profile.SharePhase && item.Part == HaloPart.Phase)) == true;
            if (HaloLayout.Same(row, _layouts.Get(scene))) continue;
            int i = (int)scene;
            _players[i] = new();
            _targets[i] = -1;
            _sources[i] = null;
            if (scene is HaloScene.Day or HaloScene.Night) _clockStart = null;
            if (scene == HaloScene.Gap) _gap = -1;
            if (row == null) continue;
            int primary = Array.FindIndex(row.Columns, c => c.Primary && c.Seconds > 0);
            _targets[i] = primary >= 0 ? primary : Array.FindIndex(row.Columns, c => c.Seconds > 0);
            // 新排版只缩小原数据源的采集范围，监测和外设权限仍由 DeskOptions 校验。
            int mask = 0;
            foreach (var item in row.Columns.SelectMany(c => c.Items))
            {
                int slot = item.Part switch
                {
                    HaloPart.Cpu => 1, HaloPart.Memory => 2, HaloPart.Weather => 3, HaloPart.Event => 4,
                    HaloPart.Uptime => 5, HaloPart.Battery => 6, HaloPart.Agenda => 8, HaloPart.Range => 9, HaloPart.Rain => 10,
                    >= HaloPart.Network and <= HaloPart.PeripheralBattery => HaloClockTheme.FirstMeter + (item.Part - HaloPart.Network),
                    _ => 0
                };
                if (slot != 0) mask |= 1 << (slot - 1);
            }
            _sources[i] = new(Computer: (mask & 3) != 0) { Desk = (mask & HaloClockTheme.DeskMask) != 0, Hidden = ~mask };
        }
        _layouts = profile.Layouts;
    }

    internal void StartFrame(bool day)
    {
        Active = null;
        if (_day != day)
        {
            if (_day != null)
            {
                foreach (var player in _players) player.Restart(false);
                _menuKey = new();
                _gap = -1;
            }
            _clockStart = null;
            _day = day;
        }
    }

    internal void PauseClock(long now)
    {
        if (_clockStart is long start && _day is bool day)
            _players[(int)(day ? HaloScene.Day : HaloScene.Night)].Pause(now - start);
    }

    internal void Seek()
    {
        _gap = -1;
        _players[(int)HaloScene.Gap].Restart(false);
        _players[(int)HaloScene.Instrumental].Restart(false);
        _menuKey = new();
    }

    internal bool Select(int column)
    {
        if (Row is not { } row || (uint)column >= row.Columns.Length || row.Columns[column].Seconds == 0) return false;
        _targets[(int)Active!.Value] = column;
        _menuKey = new();
        return true;
    }

    internal void Run(HaloClockAction action, bool previous = false)
    {
        if (Active is not { } scene || Target < 0) return;
        var player = _players[(int)scene];
        if (action == HaloClockAction.Next) player.Next(Target, previous);
        else if (action == HaloClockAction.Auto || action == HaloClockAction.Pin && CanPin)
            player.Pin(Target, action == HaloClockAction.Pin);
    }

    internal string Render(HaloScene scene, DateTime local, long now, string? notice = null,
        SongInfo? song = null, double position = 0, double offset = 0, double available = double.PositiveInfinity, int gap = -1)
    {
        if (_layouts.Get(scene) is not { } row) return "";
        var player = _players[(int)scene];
        if (scene == HaloScene.Gap && _gap != gap)
        {
            player.Restart(_gap >= 0 && gap > _gap);
            _gap = gap;
        }
        Active = scene;
        long elapsed = scene is HaloScene.Day or HaloScene.Night ? now - (_clockStart ??= _sample ? 0 : now) : (long)Math.Max(0, offset);
        var time = HaloClockHome.Stamp(position);
        var duration = song?.DurationMs > 0 ? HaloClockHome.Stamp(song.DurationMs) : null;
        var desk = home.Desk;
        int? count = _sample && !LivePreview ? 3 : home.WaitingCount(now);
        string? Read(HaloItem item)
        {
            bool compact = item.Format == 1;
            return item.Part switch
            {
                HaloPart.Time => local.ToString(compact ? "hh:mmtt" : "HH:mm", CultureInfo.InvariantCulture),
                HaloPart.Weekday => "周" + "日一二三四五六"[(int)local.DayOfWeek],
                HaloPart.Date => local.ToString(compact ? "MM月dd日" : "MM/dd", CultureInfo.InvariantCulture),
                HaloPart.Title => song?.Title?.Trim(), HaloPart.Artist => song?.Artist?.Trim(),
                HaloPart.Elapsed => time, HaloPart.Duration => duration,
                HaloPart.Progress => duration == null ? time : time + (compact ? "/" : " / ") + duration,
                HaloPart.Cpu when home.Computer is { } load => (compact ? "C" : "CPU ") + load.Cpu + "%",
                HaloPart.Memory when home.Computer is { } load => (compact ? "M" : "内存 ") + load.Memory + "%",
                HaloPart.Waiting when count > 0 || count == 0 && compact => $"待处理 {count}",
                HaloPart.Phase when _sample && !LivePreview && _sharePhase => "执行中",
                HaloPart.Phase when _sharePhase => home.Phase(now),
                HaloPart.Weather => desk.Weather, HaloPart.Event => desk.Event, HaloPart.Uptime => desk.Uptime,
                HaloPart.Battery => compact ? desk.Battery?.Replace("电量 ", "") : desk.Battery,
                HaloPart.Agenda => desk.Agenda, HaloPart.Range => desk.Range, HaloPart.Rain => desk.Rain,
                HaloPart.Phrase when _phrases.Length > 0 => _phrases[elapsed / 10000 % _phrases.Length],
                >= HaloPart.Network and <= HaloPart.PeripheralBattery =>
                    desk.Meters?.FirstOrDefault(m => m.Meter == (HaloMeter)(item.Part - HaloPart.Network)).Page,
                HaloPart.External when _sample => LivePreview ? null : "构建 72%",
                HaloPart.External when item.Path != null => (_external ??= new()).Value(item.Path, now),
                _ => null
            };
        }
        var text = player.Render(row, elapsed, available, Read, notice, desk.Meters, _sample ? PreviewItem : null);
        if (player.WaitingVisible) home.DismissNotice();
        return text;
    }
}
