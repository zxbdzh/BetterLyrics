using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 仅导入这次选定的日历副本，既不订阅外部地址也不持久化日程或文件名。
internal sealed record HaloMeeting(DateTime Start, DateTime End, string Label, bool AllDay)
{
    public static HaloMeeting[] Read(Stream input, DateTime local, bool titles)
    {
        const int limit = 512 * 1024;
        byte[] data = new byte[limit + 1];
        var length = input.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        if (length > limit) throw new InvalidDataException();
        using var reader = new StreamReader(new MemoryStream(data, 0, length), new UTF8Encoding(false, true));
        return Import(reader.ReadToEnd(), local, titles);
    }

    public static HaloMeeting[] Import(string text, DateTime local, bool titles)
    {
        if (text.Length is 0 or > 524288 || text.Contains('\0')) throw new InvalidDataException();
        var calendar = Ical.Net.Calendar.Load(text) ?? throw new InvalidDataException();
        if (calendar.Events.Count > 500) throw new InvalidDataException();
        foreach (var item in calendar.Events)
        {
            foreach (var rule in item.RecurrenceRules.Concat(item.ExceptionRules))
                if (rule.Frequency is FrequencyType.Secondly or FrequencyType.Minutely ||
                    (long)Math.Max(1, rule.ByHour.Count) * Math.Max(1, rule.ByMinute.Count) * Math.Max(1, rule.BySecond.Count) > 48)
                    throw new InvalidDataException();
        }
        static DateTime Here(CalDateTime time) => time.IsFloating || !time.HasTime ? time.Value : time.AsUtc.ToLocalTime();
        List<HaloMeeting> schedule = [];
        var until = local.Date.AddDays(31);
        var start = new CalDateTime(local.Date.AddDays(-1), null);
        foreach (var occurrence in calendar.GetOccurrences<CalendarEvent>(start, new() { MaxUnmatchedIncrementsLimit = 512 }))
        {
            var period = occurrence.Period;
            var from = Here(period.StartTime);
            if (from >= until.AddDays(2)) break;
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
            if (schedule.Count > 1024) throw new InvalidDataException();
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
