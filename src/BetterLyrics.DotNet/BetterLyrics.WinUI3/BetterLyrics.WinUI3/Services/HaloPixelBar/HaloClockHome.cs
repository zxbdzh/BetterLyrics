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
    private string[] _phrases = [], _datedPhrases = [];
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
    private string[] Phrases => _theme?.Date == true ? _datedPhrases : _phrases;
    public bool CanAdvance
    {
        get
        {
            if (Desk.Timer != null) return false;
            var next = NextPage();
            return next != 0 && next != _page;
        }
    }

    public static string[] Lines(string text) => text.Split(['\r', '\n'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static bool Fits(string phrase) => !phrase.Any(char.IsControl) &&
        Protocol.DisplayWidth(phrase) <= 25 && Protocol.FitsSinglePacket("00:00  " + phrase);

    public void SetPhrases(string[] lines)
    {
        _phrases = lines.Where(Fits).ToArray();
        _datedPhrases = _phrases.SelectMany(SplitForDate).ToArray();
        Auto();
    }

    public void Auto()
    {
        Pinned = false;
        _theme = null;
        _page = 0;
    }

    public void Pin() => Pinned = _theme != null;

    public void Next(long now)
    {
        if (_theme == null) return;
        _page = NextPage();
        _until = now + _theme.RotationSeconds * 1000L;
    }

    // 固定槽位避免天气过期或电池拔出后，已固定的页面被另一条信息替换。
    private int NextPage()
    {
        var last = 6 + (_theme?.Phrases == true ? Phrases.Length : 0);
        for (var i = 1; i <= last; i++)
        {
            var index = (_page + i - 1) % last + 1;
            if (index <= 2 ? HasComputer : index <= 6 ? NeedsDesk && Desk.Page(index) != null : true)
                return index;
        }
        return 0;
    }

    public string Render(HaloClockTheme theme, DateTime local, long now)
    {
        if (!Pinned && (_theme != theme || now >= _until + 30_000))
        {
            _theme = theme;
            _page = 0;
        }
        if (Desk.Timer is { } timer)
        {
            Layout = Protocol.Layout.Left;
            return Format(local, timer);
        }
        if (!Pinned && (now >= _until || _page == 0 || _page <= 2 && !HasComputer ||
            _page is >= 3 and <= 6 && Desk.Page(_page) == null)) Next(now);

        var right = _page switch
        {
            1 when Computer is { } cpu => $"CPU {cpu.Cpu}%",
            2 when Computer is { } memory => $"内存 {memory.Memory}%",
            >= 7 => Phrases[_page - 7],
            >= 3 => NeedsDesk ? Desk.Page(_page) ?? "" : "",
            _ => ""
        };
        // 固定页跨时段时仍使用原主题。带内容时固定左端，避免轮换长短不同的文字让时间跳动。
        Layout = _theme is { CenterTimeOnly: true, Date: false } && right.Length == 0
            ? Protocol.Layout.Center : Protocol.Layout.Left;
        var face = _theme?.Face ?? 0;
        string clock = face == 2 ? local.ToString("hh:mmtt", CultureInfo.InvariantCulture)
            : local.ToString("HH:mm", CultureInfo.InvariantCulture);
        string Join(string value) => value.Length == 0 ? clock : clock + "  " + value;
        if (_theme?.Date != true) return Join(right);
        var date = local.ToString("MM/dd", CultureInfo.InvariantCulture);
        var day = "周" + "日一二三四五六"[(int)local.DayOfWeek];
        var prefix = face == 1 ? $"{date} {day}" : $"{day} {date}";
        var full = Join(right.Length == 0 ? prefix : prefix + (face == 2 ? "  " : "    ") + right);
        if (FitsFrame(full)) return full;
        var compact = Join(date + "  " + right);
        return FitsFrame(compact) ? compact : Join(right);
    }

    private static bool FitsFrame(string frame) =>
        Protocol.DisplayWidth(frame) <= Protocol.LineCells && Protocol.FitsSinglePacket(frame);
    private static string WithDate(DateTime local, string right)
    {
        var date = "周" + "日一二三四五六"[(int)local.DayOfWeek] + local.ToString(" MM/dd", CultureInfo.InvariantCulture);
        return Format(local, right.Length == 0 ? date : date + "    " + right);
    }

    // 日期占位后，旧短句仍须完整可读。仅在短句变化时分页，同时核对屏宽和 UTF-8 报文上限。
    private static IEnumerable<string> SplitForDate(string phrase)
    {
        var part = "";
        foreach (var rune in phrase.EnumerateRunes())
        {
            var next = part + rune.ToString();
            var frame = WithDate(default, next);
            if (Protocol.DisplayWidth(frame) <= Protocol.LineCells && Protocol.FitsSinglePacket(frame))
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
            return;
        }

        if (value.Latest > _seenThrough)
        {
            _seenThrough = _waitingFor = value.Latest;
            _newNotice = true;
        }
        else if (_waitingFor != value.Latest)
        {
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

    public string? Notice(DateTime local, long now, bool allowed, double availableMs)
    {
        if (!allowed || now >= _expires) SetPending(0, 0);
        if (_pending <= 0) return null;
        if (_newNotice && availableMs >= 5000 && _expires - now >= 5000)
        {
            _newNotice = false;
            _noticeUntil = now + 5000;
        }
        return now < _noticeUntil && availableMs >= _noticeUntil - now ? Reminder(local, _pending) : null;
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
