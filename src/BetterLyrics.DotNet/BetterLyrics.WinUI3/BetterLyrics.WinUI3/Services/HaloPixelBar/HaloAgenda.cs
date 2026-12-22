using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 仅导入这次选定的日历副本，既不订阅外部地址也不持久化日程或文件名。
internal sealed record HaloMeeting(DateTime Start, DateTime End, string Label, bool AllDay)
{
    public static async Task<HaloMeeting[]> ReadAsync(Stream input, DateTime local, bool titles, CancellationToken token)
    {
        const int limit = 512 * 1024;
        byte[] data = new byte[limit + 1];
        var length = await input.ReadAtLeastAsync(data, data.Length, false, token).ConfigureAwait(false);
        if (length > limit) throw new InvalidDataException();
        using var reader = new StreamReader(new MemoryStream(data, 0, length), new UTF8Encoding(false, true));
        var text = await reader.ReadToEndAsync(token).ConfigureAwait(false);
        return Import(text, local, titles, token);
    }

    public static HaloMeeting[] Import(string text, DateTime local, bool titles, CancellationToken token = default)
    {
        if (text.Length is 0 or > 524288 || text.Contains('\0')) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        int candidates = 0;
        // 先展开折行并限制显式日期数量。包含 EXDATE，避免合并和去重前已读入过多候选。
        string folded = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", "").Replace("\n\t", "");
        using var lines = new StringReader(folded);
        while (lines.ReadLine() is { } line)
        {
            int split = line.IndexOfAny([';', ':']);
            if (split <= 0) continue;
            var key = line.AsSpan(0, split);
            if (key.Equals("RDATE", StringComparison.OrdinalIgnoreCase) || key.Equals("EXDATE", StringComparison.OrdinalIgnoreCase))
                if ((candidates += 1 + line.Count(c => c == ',')) > 1024) throw new InvalidDataException();
        }
        var calendar = Ical.Net.Calendar.Load(text) ?? throw new InvalidDataException();
        if (calendar.Events.Count > 500) throw new InvalidDataException();
        var until = local.Date.AddDays(31);
        // 保留跨时区边界的余量。Ical.Net 会从历史起点遍历带 COUNT 的规则，限制其总工作量。
        var horizon = new CalDateTime(until.AddDays(2), null);
        int work = 0;
        foreach (var item in calendar.Events)
        {
            token.ThrowIfCancellationRequested();
            var rules = item.Properties.GetMany<RecurrencePattern>("RRULE");
            foreach (var rule in rules.Concat(item.Properties.GetMany<RecurrencePattern>("EXRULE")))
            {
                if (rule.Frequency is FrequencyType.Secondly or FrequencyType.Minutely || rule.Interval <= 0 ||
                    rule.Count is <= 0 or > 4096 || rule.ByDay.Count > 62 || rule.ByMonthDay.Count > 62 ||
                    rule.ByWeekNo.Count > 106 || rule.ByYearDay.Count > 732 || rule.ByMonth.Count > 12 ||
                    rule.BySetPosition.Count > 366) throw new InvalidDataException();
                long hours = rule.Frequency == FrequencyType.Hourly ? 24 : Math.Max(1, rule.ByHour.Count);
                long daily = hours * Math.Max(1, rule.ByMinute.Count) * Math.Max(1, rule.BySecond.Count);
                if (daily > 48 || rule.ByHour.Count > 24) throw new InvalidDataException();
                if (rule.Count == null && (rule.Until == null || rule.Until > horizon)) rule.Until = horizon;
                work += rule.Count ?? (int)daily * 34;
                if (work > 32768) throw new InvalidDataException();
            }
        }
        static DateTime Here(CalDateTime time) => time.IsFloating || !time.HasTime ? time.Value : time.AsUtc.ToLocalTime();
        List<HaloMeeting> schedule = [];
        var start = new CalDateTime(local.Date.AddDays(-1), null);
        foreach (var occurrence in calendar.GetOccurrences<CalendarEvent>(start, new() { MaxUnmatchedIncrementsLimit = 512 }))
        {
            token.ThrowIfCancellationRequested();
            var period = occurrence.Period;
            var from = Here(period.StartTime);
            if (from >= until.AddDays(2)) break;
            if (++candidates > 1024) throw new InvalidDataException();
            if (occurrence.Source is not CalendarEvent evt || string.Equals(evt.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;
            var allDay = !period.StartTime.HasTime;
            var to = period.EndTime is { } end ? Here(end) : from;
            if (to <= from) to = from.AddMinutes(allDay ? 1440 : 1);
            if (to <= local || from >= until) continue;
            string label = "日程";
            if (titles && !string.IsNullOrWhiteSpace(evt.Summary))
            {
                var safe = "";
                foreach (var r in evt.Summary.Trim().EnumerateRunes())
                {
                    if (!r.IsBmp || Rune.IsControl(r) || Rune.GetUnicodeCategory(r) == System.Globalization.UnicodeCategory.Format) continue;
                    if (Protocol.DisplayWidth(safe + r) > 10) break;
                    safe += r;
                }
                if (safe.Length > 0) label = safe;
            }
            schedule.Add(new(from, to, label, allDay));
        }
        return schedule.OrderBy(e => e.Start).ToArray();
    }

    public static string? Next(HaloMeeting[] schedule, DateTime now)
    {
        HaloMeeting? day = null;
        foreach (var item in schedule)
        {
            if (item.Start.Date > now.Date) break;
            if (item.End <= now) continue;
            if (item.AllDay) { day ??= item; continue; }
            return (item.Start <= now ? "进行中 " : $"{item.Start:HH:mm} ") + item.Label;
        }
        return day == null ? null : "全天 " + day.Label;
    }
}
