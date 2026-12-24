using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// Open-Meteo / GeoNames。用户显式查找城市后才发起查询，不读取定位、IP 查询或系统区域。
internal sealed record HaloWeather(long At, string Caption, int? Rain = null, string? Range = null, long RangeUntil = 0)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 65536 };

    public bool Fresh(long utc) => At > 0 && At >= utc - 5400 && At <= utc + 300;

    public static async Task<HaloPlace[]> SearchAsync(string name, CancellationToken token,
        Func<string, CancellationToken, Task<HaloPlace[]>>? search = null)
    {
        if (name.Length is < 2 or > 60) return [];
        search ??= SearchPlacesAsync;
        var places = await search(name, token).ConfigureAwait(false);
        // 部分中文地名只收录简称。完整地名优先，避免把「沙市」等短地名截断。
        if (places.Length != 0 || name.Length < 3 || name[^1] != '市') return places;
        token.ThrowIfCancellationRequested();
        return await search(name[..^1], token).ConfigureAwait(false);
    }

    private static async Task<HaloPlace[]> SearchPlacesAsync(string name, CancellationToken token)
    {
        var url = "https://geocoding-api.open-meteo.com/v1/search?count=8&language=zh&name=" + Uri.EscapeDataString(name);
        return ParsePlaces(await Http.GetStringAsync(url, token).ConfigureAwait(false));
    }

    internal static HaloPlace[] ParsePlaces(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var rows)) return [];
        var places = new List<HaloPlace>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("name", out var name) || !row.TryGetProperty("latitude", out var lat) ||
                !row.TryGetProperty("longitude", out var lon)) continue;
            var label = name.GetString();
            if (string.IsNullOrWhiteSpace(label)) continue;
            foreach (var key in new[] { "admin1", "country" })
                if (row.TryGetProperty(key, out var item) && item.GetString() is { Length: > 0 } part && part != label)
                    label += " · " + part;
            var place = new HaloPlace(label, lat.GetDouble(), lon.GetDouble());
            if (place.Valid() && !places.Contains(place)) places.Add(place);
            if (places.Count == 8) break;
        }
        return places.ToArray();
    }

    public static async Task<HaloWeather> GetAsync(HaloPlace place, CancellationToken token)
    {
        if (!place.Valid()) throw new ArgumentException(nameof(place));
        var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={place.Latitude:F2}&longitude={place.Longitude:F2}&current=temperature_2m,weather_code&hourly=precipitation_probability&daily=temperature_2m_min,temperature_2m_max&timezone=auto&forecast_days=2&timeformat=unixtime");
        return Parse(await Http.GetStringAsync(url, token).ConfigureAwait(false));
    }

    internal static HaloWeather Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var current = doc.RootElement.GetProperty("current");
        var temperature = current.GetProperty("temperature_2m").GetDouble();
        if (temperature is not (>= -100 and <= 70)) throw new JsonException();
        var sky = current.GetProperty("weather_code").GetInt32() switch
        {
            0 or 1 => "晴", 2 => "多云", 3 => "阴", 45 or 48 => "雾",
            51 or 53 or 55 => "小雨", 56 or 57 or 66 or 67 => "冻雨",
            61 or 63 or 65 => "雨", 71 or 73 or 75 or 77 => "雪",
            80 or 81 or 82 => "阵雨", 85 or 86 => "阵雪", 95 or 96 or 99 => "雷雨",
            _ => throw new JsonException()
        };
        long now = current.GetProperty("time").GetInt64();
        // 取地点所在时区连续两天的起点，跨午夜后不再显示前一天的温度范围。
        string? range = null;
        long until = 0;
        if (doc.RootElement.TryGetProperty("daily", out var d) && d.ValueKind == JsonValueKind.Object &&
            d.TryGetProperty("time", out var starts) && starts.ValueKind == JsonValueKind.Array && starts.GetArrayLength() >= 2 &&
            starts[0].ValueKind == JsonValueKind.Number && starts[0].TryGetInt64(out long start) &&
            starts[1].ValueKind == JsonValueKind.Number && starts[1].TryGetInt64(out long end) &&
            start <= now && now < end && end - start is >= 82800 and <= 90000 &&
            FirstTemperature(d, "temperature_2m_min") is { } min && FirstTemperature(d, "temperature_2m_max") is { } max && min <= max)
        {
            range = FormattableString.Invariant($"今日 {Math.Round(min)}~{Math.Round(max)}°C");
            until = end;
        }
        return new(now, FormattableString.Invariant($"{sky} {(int)Math.Round(temperature)}°C"), RainPeak(doc.RootElement, now), range, until);
    }

    private static double? FirstTemperature(JsonElement day, string key) =>
        day.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 0 &&
        a[0].ValueKind == JsonValueKind.Number && a[0].TryGetDouble(out var v) && v is >= -100 and <= 70 ? v : null;

    private static int? RainPeak(JsonElement root, long now)
    {
        if (!root.TryGetProperty("hourly", out var h) || h.ValueKind != JsonValueKind.Object ||
            !h.TryGetProperty("time", out var times) || times.ValueKind != JsonValueKind.Array ||
            !h.TryGetProperty("precipitation_probability", out var values) || values.ValueKind != JsonValueKind.Array ||
            times.GetArrayLength() != values.GetArrayLength() || times.GetArrayLength() > 72) return null;
        int hours = 0, peak = 0;
        for (int i = 0; i < times.GetArrayLength(); i++)
        {
            if (times[i].ValueKind != JsonValueKind.Number || !times[i].TryGetInt64(out var t) || t <= now || t > now + 10800) continue;
            if (values[i].ValueKind != JsonValueKind.Number || !values[i].TryGetInt32(out int v) || v is < 0 or > 100) return null;
            int hour = (int)((t - now - 1) / 3600);
            if ((hours & (1 << hour)) != 0) return null;
            hours |= 1 << hour;
            peak = Math.Max(peak, v);
        }
        return hours == 7 ? peak : null;
    }
}
