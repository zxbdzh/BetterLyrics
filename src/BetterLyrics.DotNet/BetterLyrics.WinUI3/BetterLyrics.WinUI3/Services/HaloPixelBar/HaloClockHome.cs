using BetterLyrics.Core.Models.Settings;
using System;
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
    private int _next = 1;
    private long _until;
    private string[] _phrases = [];
    private int _pending;
    private long _expires;
    private long _noticeUntil;
    private bool _newNotice;

    public bool Pinned { get; private set; }
    public (int Cpu, int Memory)? Computer { get; set; }
    public bool NeedsComputer => _theme?.Computer == true;
    public bool CanAdvance => _theme != null && FindPage(1) != 0;

    public static string[] Lines(string text) => text.Split(['\r', '\n'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static bool Fits(string phrase) => !phrase.Any(char.IsControl) &&
        Protocol.DisplayWidth(phrase) <= 25 && Protocol.FitsSinglePacket("00:00  " + phrase);

    public void SetPhrases(string[] lines)
    {
        _phrases = lines.Where(Fits).ToArray();
        Auto();
    }

    public void Auto()
    {
        Pinned = false;
        _theme = null;
        _next = 1;
        _page = 0;
    }

    public void Pin() => Pinned = _theme != null;

    public void Next(long now)
    {
        if (_theme == null) return;
        Select(FindPage(_page + 1), now);
    }

    // 0 为时钟，1 为电脑状态，后面每一页对应一条独立短句。固定只固定页，不冻结数据。
    private int FindPage(int from)
    {
        if (from <= 1 && NeedsComputer && Computer != null) return 1;
        var phrase = Math.Max(2, from);
        return _theme?.Phrases == true && phrase - 2 < _phrases.Length ? phrase : 0;
    }

    private void Select(int page, long now)
    {
        _page = page;
        _until = now + (page == 0 ? 30_000 : 5000);
        if (page != 0) _next = page + 1;
    }

    public string Render(HaloClockTheme theme, DateTime local, long now)
    {
        if (!Pinned && (_theme != theme || now >= _until + 30_000))
        {
            Auto();
            _theme = theme;
            Select(0, now);
        }
        else if (!Pinned && now >= _until)
        {
            var page = _page == 0 ? FindPage(_next) : 0;
            if (_page == 0 && page == 0) page = FindPage(1);
            Select(page, now);
        }
        var right = _page switch
        {
            1 when Computer is { } load => $"CPU {load.Cpu}% 内存 {load.Memory}%",
            >= 2 => _phrases[_page - 2],
            _ when _theme?.Date == true => "周" + "日一二三四五六"[(int)local.DayOfWeek] + local.ToString(" MM/dd", CultureInfo.InvariantCulture),
            _ => ""
        };
        return Format(local, right);
    }

    // 仅接受已确认的有效数，不根据终端 blocked 状态猜测。来源未接通时不产生任何通知。
    public void SetPending(int count, long expires)
    {
        if (count > _pending) _newNotice = true;
        _pending = count;
        _expires = expires;
        if (count <= 0) ClearNotice();
    }

    public void ClearNotice()
    {
        _newNotice = false;
        _noticeUntil = 0;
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
        return now < _noticeUntil && availableMs >= _noticeUntil - now ? Format(local, $"待处理 {_pending}") : null;
    }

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
