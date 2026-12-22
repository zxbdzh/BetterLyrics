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
    private int _page;
    private long _until;
    private string[] _phrases = [], _datedPhrases = [], _twelveHourPhrases = [];
    private int _pending;
    private long _expires;
    private long _noticeUntil;
    private bool _newNotice;
    private long _seenThrough;
    private long _waitingFor;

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
            return next != 0 && next != CurrentPage;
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
        _page = 0;
        _meter = null;
        _pair = null;
    }

    // XInput 只暴露可复用的玩家槽位，换手柄后不能据此恢复同一台设备。
    public bool CanPin => _theme != null && _meter?.Meter != HaloMeter.Controller;
    public void Pin() => Pinned = CanPin;

    public void Next(long now)
    {
        if (_theme == null) return;
        _page = NextPage();
        _meter = _page >= Details + 10 ? Desk.Meters![_page - Details - 10].Key : null;
        _pair = _page == PairPage ? Desk.Pair : null;
        if (!CanPin) Pinned = false;
        _until = now + _theme.RotationSeconds * 1000L;
    }

    // 固定槽位避免天气过期或电池拔出后，已固定的页面被另一条信息替换。
    private int Count(int slot)
    {
        if (_theme == null || !_theme.Visible(slot)) return 0;
        return slot switch
        {
            2 when Combined => 0,
            1 or 2 => HasComputer ? 1 : 0,
            7 => _theme.Phrases ? Phrases.Length : 0,
            _ => NeedsDesk && Desk.Page(slot) != null ? 1 : 0
        };
    }

    private const int Details = 10000;
    private bool Combined => HasComputer && NeedsDesk && Desk.Template == 1 && _theme!.Visible(1) && _theme.Visible(2);
    private const int PairPage = Details + 1;
    private HaloDeskPair? _pair;

    // 只在本次实际可轮播的页中合并。外设有多个实例，继续使用带会话编号的单独页。
    private int FieldPage(HaloDeskField field)
    {
        int slot = (int)field + 1;
        if (slot <= 6) return Count(slot) > 0 ? slot : 0;
        if (slot <= 9) return (slot == 8 || _theme!.Visible(3)) && Desk.Page(slot) != null ? Details + slot : 0;
        if (Desk.Meters is not { } meters) return 0;
        var meter = (HaloMeter)(field - HaloDeskField.Network);
        int index = Array.FindIndex(meters, r => r.Meter == meter);
        return index < 0 ? 0 : Details + 10 + index;
    }

    private string? Single(int page) => page switch
    {
        >= Details => NeedsDesk ? Desk.Page(page - Details) : null,
        1 when Combined && Computer is { } load => $"CPU {load.Cpu}% 内存 {load.Memory}%",
        1 when Computer is { } cpu => $"CPU {cpu.Cpu}%",
        2 when Computer is { } memory => $"内存 {memory.Memory}%",
        >= 7 => Phrases[page - 7],
        >= 3 => NeedsDesk ? Desk.Page(page) : null,
        _ => null
    };

    private (int Left, int Right, string? Text) Pair()
    {
        if (!NeedsDesk || Desk.Template != 3 || Desk.Pair is not { } fields || !fields.Valid()) return default;
        int left = FieldPage(fields.Left), right = FieldPage(fields.Right);
        if (left == 0 || right == 0) return default;
        string joined = $"{Single(left)}  {Single(right)}";
        var prefix = _theme!.Face == 2 ? "12:00PM  " : "00:00  ";
        // 自选合页按月日两侧各两格预留空间。更窄的间距只用于拆开后的单页和电脑状态。
        if (_theme.Date) prefix += "12/31  ";
        return FitsFrame(prefix + joined) ? (left, right, joined) : default;
    }

    private IEnumerable<int> Pages()
    {
        var pair = Pair();
        if (pair.Text != null) yield return PairPage;
        foreach (var page in SinglePages())
            if (page != pair.Left && page != pair.Right) yield return page;
    }

    private IEnumerable<int> SinglePages()
    {
        if (_theme == null) yield break;
        if (NeedsDesk && Desk.Template == 2 && Desk.Agenda != null) yield return Details + 8;
        foreach (char c in _theme.Order)
        {
            int slot = c - '0';
            for (int i = 0; i < Count(slot); i++) yield return slot + i;
        }
        if (!NeedsDesk) yield break;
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
            if (_page == PairPage && Desk.Pair != _pair) return 0;
            if (_page < Details + 10) return _page;
            if (Desk.Meters is not { } pages) return 0;
            int index = Array.FindIndex(pages, p => p.Key == _meter);
            return index < 0 ? 0 : Details + 10 + index;
        }
    }

    private int NextPage()
    {
        int current = CurrentPage;
        var first = 0;
        bool found = false;
        foreach (int id in Pages())
        {
            if (first == 0) first = id;
            if (found) return id;
            found = id == current;
        }
        // 旧数据失效也要从原槽位向后找，而不是跳到自定义顺序的开头。
        if (!found && first != PairPage && _page is >= 1 and <= 6 && _theme != null)
        {
            int start = _theme.Order.IndexOf((char)('0' + _page));
            for (int i = start + 1; i < _theme.Order.Length; i++)
                if (Count(_theme.Order[i] - '0') > 0) return _theme.Order[i] - '0';
            foreach (int id in Pages()) if (id >= Details && !(id == Details + 8 && Desk.Template == 2)) return id;
        }
        return first;
    }

    internal static readonly string[] Labels = ["CPU", "内存", "天气", "纪念日", "开机时长", "电量", "短句"];
    internal string RotationSummary()
    {
        if (_theme == null) return "";
        int pages = Pages().Count();
        List<string> skipped = [];
        foreach (var c in _theme.Order)
        {
            var slot = c - '0';
            var count = Count(slot);
            if (count > 0 || !_theme.Visible(slot)) continue;
            if (slot == 7 && _theme.Phrases) skipped.Add("未填写短句");
            if (slot is >= 3 and <= 6 && NeedsDesk)
                skipped.Add(slot switch { 3 => "天气未启用或已过期", 4 => "无纪念日", 5 => "开机时长未启用", _ => "电量未启用或无电池" });
        }
        var next = NextPage();
        string label = next switch { PairPage => "自选合页", Details + 7 => "高低温", Details + 8 => "日程", Details + 9 => "降水", >= Details + 10 => "监测", 0 => "", _ => Labels[Math.Min(7, next) - 1] };
        var text = pages < 2 ? "常显" : $"{pages} 页 · 一轮 {pages * RotationSeconds} 秒 · 下一页 {label}";
        if (Pinned) text = "已固定 · " + text;
        return skipped.Count == 0 ? text : text + " · 跳过：" + string.Join("、", skipped);
    }

    public string Render(HaloClockTheme theme, DateTime local, long now)
    {
        if (!Pinned && (_theme != theme || now >= _until + 30_000))
        {
            _theme = theme;
            _page = 0;
        }
        var face = _theme?.Face ?? 0;
        var clock = local.ToString(face == 2 ? "hh:mmtt" : "HH:mm", CultureInfo.InvariantCulture);
        if (Desk.Timer is { } timer)
        {
            Layout = Protocol.Layout.Left;
            return clock + "  " + timer;
        }
        var pair = Pair();
        var current = CurrentPage;
        string? Content(int page) => page == PairPage ? (_pair == Desk.Pair ? pair.Text : null) : Single(page);
        // 固定时如原组合已失效，只留时间和日期。恢复轮播后按当前数据拆成两页。
        if (!Pinned && (now >= _until || current == 0 || Content(current) == null ||
            current == pair.Left || current == pair.Right)) Next(now);
        var right = Content(CurrentPage) ?? "";
        // 固定页跨时段时仍使用原主题。带内容时固定左端，避免轮换长短不同的文字让时间跳动。
        Layout = _theme is { CenterTimeOnly: true, Date: false } && right.Length == 0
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
        var compact = Join(date + "  " + right);
        if (FitsFrame(compact)) return compact;
        // 最长的进行中日程需要 17 格，双向速率和满载的电脑状态需要 18 格。
        var tight = Join(date + " " + right);
        if (FitsFrame(tight)) return tight;
        var minimal = $"{clock} {date} {right}";
        return FitsFrame(minimal) ? minimal : Join(date);
    }

    private static bool FitsFrame(string frame) =>
        Protocol.DisplayWidth(frame) <= Protocol.LineCells && Protocol.FitsSinglePacket(frame);
    // 只在短句变化时分页，同时核对屏宽和 UTF-8 报文上限。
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
        if (!enabled) _seenThrough = 0;
        else if (_seenThrough == 0) _seenThrough = utc;
        if (!enabled || snapshot is not { } value || !value.Fresh(utc) || value.Latest == 0)
        {
            SetPending(0, 0);
            NoticeReason = !enabled ? "此时段未启用提醒" : snapshot?.Fresh(utc) == true ? "暂无新提醒" : "提醒栏未连接或已过期";
            return;
        }

        if (value.Latest > _seenThrough)
        {
            _seenThrough = _waitingFor = value.Latest;
            _newNotice = true;
        }
        else if (_waitingFor != value.Latest)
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
        SetPending(0, 0);
    }

    public string NoticeReason { get; private set; } = "暂无新提醒";

    internal void PrioritizePlayback()
    {
        if (_newNotice) NoticeReason = "唱词、曲名或开唱倒数优先 · 等待完整空档";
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
        if (_newNotice && availableMs >= 5000 && _expires - now >= 5000)
        {
            _newNotice = false;
            _noticeUntil = now + 5000;
        }
        var showing = now < _noticeUntil && availableMs >= _noticeUntil - now;
        NoticeReason = showing ? "正在显示 · 本次只提醒一次" : !_newNotice ? "本次已提醒，不再重播"
            : availableMs < 5000 ? $"空档剩 {Math.Max(0, availableMs) / 1000:0.###} 秒 · 还差 {(5000 - Math.Max(0, availableMs)) / 1000:0.###} 秒"
            : "数据即将失效 · 有效时间不足 5 秒";
        return showing ? Reminder(local, _pending) : null;
    }

    internal static string Reminder(DateTime local, int? count) =>
        Format(local, count is > 0 and <= 9999 ? $"待处理 {count}" : "");

    public static string Progress(DateTime local, double positionMs, double durationMs)
    {
        static string Stamp(double ms)
        {
            var seconds = (int)Math.Clamp(double.IsFinite(ms) ? ms / 1000 : 0, 0, 359999);
            return seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
                : $"{seconds / 60:00}:{seconds % 60:00}";
        }
        return Format(local, durationMs > 0 && double.IsFinite(durationMs)
            ? $"{Stamp(Math.Min(positionMs, durationMs))}/{Stamp(durationMs)}" : Stamp(positionMs));
    }

    private static string Format(DateTime local, string right) => local.ToString("HH:mm", CultureInfo.InvariantCulture) +
        (right.Length > 0 ? "  " + right : "");
}
