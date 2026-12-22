using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// Open-Meteo / GeoNames。用户显式查找城市后才发起查询，不读取定位、IP 查询或系统区域。
internal sealed record HaloWeather(long At, string Caption, int? Rain = null)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 65536 };

    public bool Fresh(long utc) => At > 0 && At >= utc - 5400 && At <= utc + 300;

    public static async Task<HaloPlace[]> SearchAsync(string name, CancellationToken token)
    {
        if (name.Length is < 2 or > 60) return [];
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
        var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={place.Latitude:F2}&longitude={place.Longitude:F2}&current=temperature_2m,weather_code&hourly=precipitation_probability&forecast_days=2&timeformat=unixtime");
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
        int? rain = null;
        if (doc.RootElement.TryGetProperty("hourly", out var h) && h.ValueKind == JsonValueKind.Object &&
            h.TryGetProperty("time", out var times) && times.ValueKind == JsonValueKind.Array &&
            h.TryGetProperty("precipitation_probability", out var values) && values.ValueKind == JsonValueKind.Array &&
            times.GetArrayLength() == values.GetArrayLength() && times.GetArrayLength() <= 72)
        {
            int count = 0;
            for (int i = 0; i < times.GetArrayLength(); i++)
                if (times[i].ValueKind == JsonValueKind.Number && times[i].TryGetInt64(out var t) &&
                    t > now && t <= now + 10800 && values[i].ValueKind == JsonValueKind.Number &&
                    values[i].TryGetInt32(out int v) && v is >= 0 and <= 100)
                {
                    count++;
                    rain = Math.Max(rain ?? 0, v);
                }
            if (count != 3) rain = null;
        }
        return new(now, FormattableString.Invariant($"{sky} {(int)Math.Round(temperature)}°C"), rain);
    }
}
