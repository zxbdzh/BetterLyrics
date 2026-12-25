using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloClockAction { Next, Pin, Auto, Resume }
// 本地时间只用于走时和选主题；轮播、短显和过期按单调时钟计算。
internal sealed class HaloClockHome
{
    public const int MaxPhraseLength = 2048;
    private HaloClockTheme? _theme;
    private int _page, _part;
    private long _until;
    private string[] _phrases = [], _datedPhrases = [], _twelveHourPhrases = [];
    private int _pending;
    internal string WaitingText => $"待处理 {_pending}";
    private long _expires;
    private long _noticeUntil;
    private bool _newNotice;
    private HaloWaitSnapshot? _live;
    private long _liveUntil;
    private long _seenThrough;
    internal int? WaitingCount(long now) => now < _liveUntil ? _live?.Count : null;
    internal string? Phase(long now) => now >= _liveUntil ? null : _live?.Signal switch
    {
        1 => "已完成", 2 => "思考中", 3 => "执行中", 4 => "出错", 5 => "等待中", _ => null
    };

    internal void DismissNotice()
    {
        _noticeUntil = 0;
        _newNotice = false;
        _waitingFor = 0;
    }

    internal void InterruptNotice() => _noticeUntil = 0;
    private long _waitingFor;
    private bool? _dayPeriod;
    public bool Pinned { get; private set; }
    public (int Cpu, int Memory)? Computer { get; set; }
    public HaloDeskPages Desk { get; set; }
    public bool NeedsDesk => _theme?.Desk == true;
    public bool NeedsComputer => _theme?.Computer == true;
    public int RotationSeconds => _theme?.RotationSeconds ?? 5;
    public Protocol.Layout Layout { get; private set; } = Protocol.Layout.Left;
    private bool HasComputer => NeedsComputer && Computer.HasValue;
    private string[] Phrases => _theme?.Date == true ? _datedPhrases :
        _theme?.Face == 2 ? _twelveHourPhrases : _phrases;
    public bool CanAdvance
    {
        get
        {
            if (Desk.Timer != null) return false;
            var next = NextPage();
            return next.Id != 0 && next != (CurrentPage, _part);
        }
    }

    public static string[] Lines(string text) => text.Split(['\r', '\n'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static bool Fits(string phrase) => !phrase.Any(char.IsControl) &&
        Protocol.DisplayWidth(phrase) <= 25 && Protocol.FitsSinglePacket("00:00  " + phrase);

    public void SetPhrases(string[] lines)
    {
        _phrases = lines.Where(Fits).ToArray();
        _datedPhrases = _phrases.SelectMany(line => Split(line, "00:00  周一 01/01    ")).ToArray();
        _twelveHourPhrases = _phrases.SelectMany(line => Split(line, "12:00AM  ")).ToArray();
        Auto();
    }

    public void Auto()
    {
        Pinned = false;
        _theme = null;
        _page = _part = 0;
        _meter = null;
    }
    // XInput 只暴露可复用的玩家槽位，换手柄后不能据此恢复同一台设备。
    public bool CanPin => _theme != null && _meter?.Meter != HaloMeter.Controller;
    public void Pin() => Pinned = CanPin;

    public void Next(long now, bool previous = false)
    {
        if (_theme == null) return;
        if (previous)
        {
            var pages = Pages().ToArray();
            int i = Array.IndexOf(pages, (CurrentPage, _part));
            (_page, _part) = pages.Length == 0 ? default : pages[i <= 0 ? pages.Length - 1 : i - 1];
        }
        else (_page, _part) = NextPage();
        _meter = _page >= Details + 10 ? Desk.Meters![_page - Details - 10].Key : null;
        if (!CanPin) Pinned = false;
        _until = now + _theme.RotationSeconds * 1000L;
    }

    // 固定槽位避免天气过期或电池拔出后，已固定的页面被另一条信息替换。
    private int Count(int slot)
    {
        if (_theme == null || !_theme.Visible(slot)) return 0;
        return slot switch
        {
            1 or 2 => HasComputer ? 1 : 0,
            7 => _theme.Phrases ? Phrases.Length : 0,
            _ => NeedsDesk && Desk.Page(slot) != null ? 1 : 0
        };
    }

    private const int Details = 10000;

    private string? Single(int page) => page switch
    {
        >= Details => NeedsDesk ? Desk.Page(page - Details) : null,
        1 when Computer is { } cpu => $"CPU {cpu.Cpu}%",
        2 when Computer is { } memory => $"内存 {memory.Memory}%",
        >= 7 => Phrases[page - 7],
        >= 3 => NeedsDesk ? Desk.Page(page) : null,
        _ => null
    };

    // 用原读数标识和段号固定页面，其他采样增减时不会切到另一台设备。
    private IEnumerable<(int Id, int Part)> Pages()
    {
        foreach (int page in SinglePages())
        {
            yield return (page, 0);
            if (Single(page) is { } value && Overflow(page, value) is { } parts)
                for (int i = 1; i < parts.Length; i++) yield return (page, i);
        }
    }

    private string? Content()
    {
        int page = CurrentPage;
        if (Single(page) is not { } value) return null;
        return Overflow(page, value) is { } parts ? parts.ElementAtOrDefault(_part) : _part == 0 ? value : null;
    }

    private string[]? Overflow(int page, string value)
    {
        if (_theme?.Date != true) return null;
        var prefix = _theme.Face == 2 ? "12:00AM  周一 01/01 " : "00:00  周一 01/01 ";
        if (FitsFrame(prefix + value)) return null;

        int space = value.IndexOf(' ');
        if (page == Details + 8 && space > 0)
            return [value[..space] + " 日程", .. Split(value[(space + 1)..], prefix)];
        if (page >= Details + 10 && Desk.Meters![page - Details - 10].Meter is HaloMeter.Network or HaloMeter.Disk)
            return SplitRates(value);
        if (page == Details + 7 && value.StartsWith("今日 ") && FitsFrame(prefix + value[3..])) return [value[3..]];
        return Split(value, prefix).ToArray();
    }

    // 速率的单位写在末尾。窄屏只按方向拆分，不能把同一个读数拆成两页。
    internal static string[]? SplitRates(string value)
    {
        int boundary = value.LastIndexOf(' ');
        if (boundary <= 1 || boundary + 1 >= value.Length || value[boundary + 1] is not ('上' or '写')) return null;
        return [value[..boundary] + "/s", value[(boundary + 1)..].Insert(1, " ")];
    }

    private IEnumerable<int> SinglePages(int start = 0)
    {
        if (_theme == null) yield break;
        bool legacy = _theme.Order.Length == HaloClockTheme.DefaultOrder.Length;
        if (legacy && start == 0 && NeedsDesk && Desk.Template == 2 && Desk.Agenda != null) yield return Details + 8;
        for (int n = start; n < _theme.Order.Length; n++)
        {
            int slot = HaloClockTheme.Slot(_theme.Order[n]);
            if (!_theme.Selected(slot)) continue;
            if (slot <= 7)
            {
                for (int i = 0; i < Count(slot); i++) yield return slot + i;
            }
            else if (slot < HaloClockTheme.FirstMeter)
            {
                int field = slot switch { 8 => 8, 9 => 7, _ => 9 };
                if (Desk.Page(field) != null) yield return Details + field;
            }
            else if (Desk.Meters is { } meters)
            {
                var kind = (HaloMeter)(slot - HaloClockTheme.FirstMeter);
                for (int i = 0; i < meters.Length; i++)
                    if (meters[i].Meter == kind) yield return Details + 10 + i;
            }
        }
        // 实验区可独立预览旧七项主题，仍沿用采样器给出的监测顺序。
        if (!legacy || !NeedsDesk) yield break;
        if (Desk.Template != 2 && Desk.Agenda != null) yield return Details + 8;
        if (Desk.Range != null && _theme.Visible(3)) yield return Details + 7;
        if (Desk.Rain != null && _theme.Visible(3)) yield return Details + 9;
        for (int i = 0; i < (Desk.Meters?.Length ?? 0); i++) yield return Details + 10 + i;
    }

    private (HaloMeter Meter, string? Device)? _meter;
    // 监测项随采样增减。翻页和判断末页都从当前标识的新位置开始。
    private int CurrentPage
    {
        get
        {
            if (_page < Details + 10) return _page;
            if (Desk.Meters is not { } pages) return 0;
            int index = Array.FindIndex(pages, p => p.Key == _meter);
            return index < 0 ? 0 : Details + 10 + index;
        }
    }

    private (int Id, int Part) NextPage()
    {
        int current = CurrentPage;
        (int Id, int Part) first = default;
        bool found = false;
        foreach (var id in Pages())
        {
            if (first == default) first = id;
            if (found) return id;
            found = id == (current, _part);
        }
        // 旧数据失效也要从原槽位向后找，而不是跳到自定义顺序的开头。
        if (!found && _page != 0 && _theme != null)
        {
            int slot = _page switch
            {
                >= Details + 10 when _meter is { } key => HaloClockTheme.FirstMeter + (int)key.Meter,
                Details + 7 => 9, Details + 8 => 8, Details + 9 => 10,
                _ => Math.Min(7, _page)
            };
            int start = _theme.Order.IndexOf(HaloClockTheme.AllSlots[slot - 1]);
            if (start >= 0)
                foreach (var page in SinglePages(start + 1)) return (page, 0);
        }
        return first;
    }

    internal static readonly string[] Labels = ["CPU", "内存", "天气", "纪念日", "开机时长", "电量", "短句",
        "日程", "今日高低温", "降水概率", .. HaloMeterPlan.Labels];
    internal string RotationSummary()
    {
        if (_theme == null) return "";
        int pages = Pages().Count();
        List<string> skipped = [];
        foreach (var c in _theme.Order)
        {
            var slot = HaloClockTheme.Slot(c);
            if (slot > 7) continue;
            var count = Count(slot);
            if (count > 0 || !_theme.Visible(slot)) continue;
            if (slot == 7 && _theme.Phrases) skipped.Add("未填写短句");
            if (slot is >= 3 and <= 6 && NeedsDesk)
                skipped.Add(slot switch { 3 => "天气未启用或已过期", 4 => "无纪念日", 5 => "开机时长未启用", _ => "电量未启用或无电池" });
        }
        var next = NextPage().Id;
        string label = next switch { Details + 7 => "高低温", Details + 8 => "日程", Details + 9 => "降水", >= Details + 10 => "监测", 0 => "", _ => Labels[Math.Min(7, next) - 1] };
        var text = pages < 2 ? "常显" : $"{pages} 页 · 一轮 {pages * RotationSeconds} 秒 · 下一页 {label}";
        if (Pinned) text = "已固定 · " + text;
        return skipped.Count == 0 ? text : text + " · 跳过：" + string.Join("、", skipped);
    }

    internal void SetPeriod(bool? dayPeriod)
    {
        if (dayPeriod is bool period && _dayPeriod is bool previous && period != previous)
        {
            // 日夜切换清掉固定页，避免旧时段的读数选择带入新主题。
            Auto();
            _until = 0;
        }
        if (dayPeriod.HasValue) _dayPeriod = dayPeriod;
    }

    public string Render(HaloClockTheme theme, DateTime local, long now, bool? dayPeriod = null, string? notice = null)
    {
        SetPeriod(dayPeriod);
        if (!Pinned && (_theme != theme || now >= _until + 30_000))
        {
            _theme = theme;
            _page = _part = 0;
        }
        var face = _theme?.Face ?? 0;
        var clock = local.ToString(face == 2 ? "hh:mmtt" : "HH:mm", CultureInfo.InvariantCulture);
        if (Desk.Timer is { } timer)
        {
            Layout = Protocol.Layout.Left;
            return clock + "  " + timer;
        }
        var content = Content();
        if (!Pinned && (now >= _until || content == null))
        {
            Next(now);
            content = Content();
        }
        var right = notice ?? content ?? "";
        Layout = _theme is { CenterTimeOnly: true } && right.Length == 0
            ? Protocol.Layout.Center : Protocol.Layout.Left;
        string Join(string value) => value.Length == 0 ? clock : clock + "  " + value;
        if (_theme?.Date != true) return Join(right);
        var date = local.ToString("MM/dd", CultureInfo.InvariantCulture);
        var day = "周" + "日一二三四五六"[(int)local.DayOfWeek];
        var prefix = face switch
        {
            1 => $"{date} {day}", 3 => $"{local:MM月dd日}",
            4 => $"W{ISOWeek.GetWeekOfYear(local):00} {day}", _ => $"{day} {date}"
        };
        var full = Join(right.Length == 0 ? prefix : prefix + (face == 2 ? "  " : "    ") + right);
        if (FitsFrame(full)) return full;
        var tight = Join(prefix + " " + right);
        return FitsFrame(tight) ? tight : Join(prefix);
    }

    public static string Stamp(double ms)
    {
        var seconds = (int)Math.Clamp(double.IsFinite(ms) ? ms / 1000 : 0, 0, 359999);
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60:00}:{seconds % 60:00}";
    }

    private static bool FitsFrame(string frame) =>
        Protocol.DisplayWidth(frame) <= Protocol.LineCells && Protocol.FitsSinglePacket(frame);
    // 分页同时核对屏宽和 UTF-8 报文上限。
    private static IEnumerable<string> Split(string phrase, string prefix)
    {
        var part = "";
        foreach (var rune in phrase.EnumerateRunes())
        {
            var next = part + rune.ToString();
            if (FitsFrame(prefix + next))
            {
                part = next;
                continue;
            }
            if (!string.IsNullOrWhiteSpace(part)) yield return part;
            part = rune.ToString();
        }
        if (!string.IsNullOrWhiteSpace(part)) yield return part;
    }

    // 首次启用、重连、解除锁屏都只接收此后的事件。心跳续期不重复提醒。
    public void UpdateWaiting(HaloWaitSnapshot? snapshot, long utc, long now, bool enabled)
    {
        // 常驻读数与一次性提醒相互独立，断联后重新建立事件基线。
        var fresh = snapshot?.Fresh(utc) == true;
        if (_live != null && (!fresh || now >= _liveUntil)) ResetWaiting();
        _live = fresh ? snapshot : null;
        _liveUntil = _live == null ? 0 : now + _live.Lifetime - (utc - _live.At);
        if (!enabled) _seenThrough = 0;
        else if (_seenThrough == 0) _seenThrough = utc;
        if (!enabled || snapshot is not { } value || !value.Fresh(utc) || value.Count == 0)
        {
            SetPending(0, 0);
            NoticeReason = !enabled ? "此时段未启用提醒" : snapshot?.Fresh(utc) == true ? "暂无新提醒" : "提醒栏未连接或已过期";
            return;
        }

        if (value.Latest > _seenThrough)
        {
            _seenThrough = value.Latest;
            _waitingFor = value.Latest;
            // 新事件合并到正在显示的总数，不重新计时。最新一条先处理时，保留其余数量。
            _newNotice = now >= _noticeUntil;
        }
        else if (_waitingFor == 0)
        {
            NoticeReason = "无新增等待，不补播旧提醒";
            // 最近一条已撤回，不能把剩余的旧等待当成新提醒。
            SetPending(0, 0);
            return;
        }
        _pending = value.Count;
        _expires = now + HaloWaitSnapshot.LifetimeMs - (utc - value.At);
    }

    // 仅接受已确认的有效数，不根据终端 blocked 状态猜测。来源未接通时不产生任何通知。
    public void SetPending(int count, long expires)
    {
        if (count > _pending) _newNotice = true;
        _pending = count;
        _expires = expires;
        if (count > 0) return;
        _newNotice = false;
        _waitingFor = 0;
        _noticeUntil = 0;
    }

    // 歌曲或连接已变化，下一次轮询前尚未读到的旧事件也不能带到新场景。
    public void ResetWaiting()
    {
        _seenThrough = 0;
        _live = null;
        SetPending(0, 0);
    }

    public string NoticeReason { get; private set; } = "暂无新提醒";

    internal void PrioritizePlayback()
    {
        if (_newNotice) NoticeReason = "唱词、曲名或开唱倒数优先 · 等待至少 2 秒空档";
    }

    public string? Notice(DateTime local, long now, bool allowed, double availableMs)
    {
        if (!allowed || now >= _expires)
        {
            if (!allowed) NoticeReason = "此时段提醒已关闭";
            else if (_pending > 0) NoticeReason = "提醒已过期";
            SetPending(0, 0);
        }
        if (_pending <= 0) return null;
        if (_newNotice && availableMs >= 2000 && _expires - now >= 2000)
        {
            _newNotice = false;
            _noticeUntil = now + (long)Math.Min(5000, Math.Min(availableMs, _expires - now));
        }
        if (availableMs < _noticeUntil - now) InterruptNotice();
        var showing = now < _noticeUntil;
        NoticeReason = showing ? "正在显示 · 本次只提醒一次" : !_newNotice ? "本次已提醒，不再重播"
            : availableMs < 2000 ? $"空档剩 {Math.Max(0, availableMs) / 1000:0.###} 秒 · 还差 {(2000 - Math.Max(0, availableMs)) / 1000:0.###} 秒"
            : "数据即将失效 · 有效时间不足 2 秒";
        return showing ? Reminder(local, _pending) : null;
    }

    internal static string Reminder(DateTime local, int? count) =>
        Format(local, count is > 0 and <= 9999 ? $"待处理 {count}" : "");

    public static string Progress(DateTime local, double positionMs, double durationMs)
    {
        return Format(local, durationMs > 0 && double.IsFinite(durationMs)
            ? $"{Stamp(Math.Min(positionMs, durationMs))}/{Stamp(durationMs)}" : Stamp(positionMs));
    }

    private static string Format(DateTime local, string right) => local.ToString("HH:mm", CultureInfo.InvariantCulture) +
        (right.Length > 0 ? "  " + right : "");
}
