using BetterLyrics.Core.Models.Settings;
using System;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 地点和纪念日不随 AppSettings 导出。计时仅在此次应用会话中有效。
internal sealed record HaloPlace(string Label, double Latitude, double Longitude)
{
    public bool Valid() => Label is { Length: > 0 and <= 120 } &&
        Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;
    public override string ToString() => Label;
}

// 枚举值保存在本机设置中，顺序与自选合页的两个列表一致。
internal enum HaloDeskField
{
    Cpu, Memory, Weather, Event, Uptime, Battery, Range, Agenda, Rain,
    Network, Disk, Gpu, VideoMemory, Fps, CpuTemperature, GpuTemperature
}

internal sealed record HaloDeskPair(HaloDeskField Left, HaloDeskField Right)
{
    public static readonly string[] Labels = ["CPU", "内存", "天气", "纪念日", "开机时长", "电脑电量", "今日高低温", "日程", "降水概率",
        .. HaloMeterPlan.Labels[..(int)HaloMeter.Controller]];
    public bool Valid() => Enum.IsDefined(Left) && Enum.IsDefined(Right) && Left != Right;
    public bool UsesComputer => Left is HaloDeskField.Cpu or HaloDeskField.Memory || Right is HaloDeskField.Cpu or HaloDeskField.Memory;
}

internal sealed record HaloDeskOptions(HaloPlace? Place = null, DateOnly? Anniversary = null,
    string Label = "", bool Annual = false, bool Uptime = false, bool Battery = false,
    bool Hardware = false, bool Peripherals = false, bool Game = false, bool Rain = false, int Template = 0, bool TemperatureRange = false,
    HaloMeterPlan? MeterPlan = null, HaloDeskPair? Pair = null)
{
    public bool Valid() => MeterPlan?.Valid() != false && Template is >= 0 and <= 3 &&
        (Template == 3 ? Pair?.Valid() == true : Pair?.Valid() != false) && Place?.Valid() != false && Label != null && Label.Length <= 8 &&
        Protocol.DisplayWidth(Label) <= 6 && HaloClockHome.Fits(Label);

    public bool Allows(HaloMeter meter) => (MeterPlan?.Includes(meter) ?? true) && (meter switch
    {
        HaloMeter.Fps => Game,
        HaloMeter.Controller or HaloMeter.Battery => Peripherals,
        _ => Hardware
    });

    // 权限是上限。即使另一时段允许监测，本时段没选的读数也不采集。
    internal HaloDeskOptions ForTheme(HaloClockTheme theme)
    {
        int hidden = theme.Desk ? theme.Hidden >> (HaloClockTheme.FirstMeter - 1) : 511;
        var plan = MeterPlan ?? new();
        hidden |= plan.Hidden;
        return this with
        {
            Hardware = Hardware && (hidden & 0b001101111) != 0b001101111,
            Peripherals = Peripherals && (hidden & 0b110000000) != 0b110000000,
            Game = Game && (hidden & (1 << (int)HaloMeter.Fps)) == 0,
            MeterPlan = plan with { Hidden = hidden }
        };
    }

    internal HaloClockTheme Upgrade(HaloClockTheme theme)
    {
        if (theme.Order.Length == HaloClockTheme.AllSlots.Length) return theme;
        var plan = MeterPlan ?? new();
        var order = theme.Order + "89A" + string.Concat(plan.Order.Select(c => HaloClockTheme.AllSlots[10 + c - '0']));
        int hidden = theme.Hidden;
        if (!Uptime) hidden |= 1 << 4;
        if (!Battery) hidden |= 1 << 5;
        if (Place == null) hidden |= 1 << 2;
        if (Anniversary == null) hidden |= 1 << 3;
        if (!TemperatureRange || !theme.Visible(3)) hidden |= 1 << 8;
        if (!Rain || !theme.Visible(3)) hidden |= 1 << 9;
        for (int i = 0; i < plan.Order.Length; i++)
            if (!Allows((HaloMeter)i)) hidden |= 1 << (10 + i);

        // 旧版自选合页在最前，电脑合页在 CPU 的位置。只移动槽位，绝不借迁移打开数据源。
        if (theme.Desk)
        {
            if (Template == 3 && Pair is { } pair)
            {
                const string fields = "12345698ABCDEFGH";
                var first = fields[(int)pair.Left];
                var second = fields[(int)pair.Right];
                order = $"{first}{second}" + string.Concat(order.Where(c => c != first && c != second));
            }
            else if (Template == 1 && theme.Selected(1) && theme.Selected(2))
                order = order.Replace("2", "").Replace("1", "12");
            else if (Template == 2) order = "8" + order.Replace("8", "");
        }
        return theme with { Order = order, Hidden = hidden };
    }

    public string Encode() => JsonSerializer.Serialize(this, HaloDeskJson.Default.HaloDeskOptions);
    public static HaloDeskOptions Decode(string? data)
    {
        if (string.IsNullOrEmpty(data)) return new();
        try
        {
            var value = JsonSerializer.Deserialize(data, HaloDeskJson.Default.HaloDeskOptions);
            return value?.Valid() == true ? value : new();
        }
        catch (JsonException) { return new(); }
    }

    public string? Event(DateOnly today)
    {
        if (Anniversary is not { } date) return null;
        if (Annual && date < today)
        {
            var year = today.Year;
            // 闰日按当年二月最后一天显示。
            date = date.AddYears(year - date.Year);
            if (date < today && year < 9999) date = Anniversary.Value.AddYears(year + 1 - Anniversary.Value.Year);
        }
        var days = date.DayNumber - today.DayNumber;
        var label = string.IsNullOrWhiteSpace(Label) ? "纪念日" : Label.Trim();
        return label + (days == 0 ? "今天" : days > 0 ? $"-{days}天" : $"+{-days}天");
    }
}

[JsonSerializable(typeof(HaloDeskOptions))]
internal partial class HaloDeskJson : JsonSerializerContext { }

internal readonly record struct HaloTimer(long Start, long? Pause, long Duration, bool Focus = false)
{
    public HaloTimer Toggle(long now) => Pause is long p
        ? this with { Start = Start + Math.Max(0, now - p), Pause = null } : this with { Pause = now };

    public bool Done(long now) => Duration > 0 && (Pause ?? now) - Start >= Duration;
    public string? Read(long now)
    {
        var elapsed = Math.Max(0, (Pause ?? now) - Start);
        if (Done(now)) return elapsed < Duration + 10_000 ? "时间到" : null;
        long seconds = Duration == 0 ? elapsed / 1000 : (Duration - elapsed + 999) / 1000;
        if (Focus && !Pause.HasValue)
        {
            var phase = elapsed % 1800000;
            var work = phase < 1500000;
            seconds = ((work ? 1500000 : 1800000) - phase + 999) / 1000;
            return $"{(work ? "专注" : "休息")} {elapsed / 1800000 + 1}/4 {seconds / 60:00}:{seconds % 60:00}";
        }
        var prefix = Pause.HasValue ? "暂停" : Duration == 0 ? "秒表" : "倒计时";
        return FormattableString.Invariant($"{prefix} {seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }
}

internal readonly record struct HaloDeskPages(string? Timer, string? Weather, string? Event, string? Uptime, string? Battery,
    string? Agenda = null, string? Rain = null, HaloReading[]? Meters = null, int Template = 0, string? Range = null, HaloDeskPair? Pair = null)
{
    public string? Page(int index) => index switch { 3 => Weather, 4 => Event, 5 => Uptime, 6 => Battery,
        7 => Range, 8 => Agenda, 9 => Rain, >= 10 when Meters != null && index - 10 < Meters.Length => Meters[index - 10].Page, _ => null };
}

// 音响后台和设置窗口共享同一份计时与天气，不依赖窗口定时器。网络操作不占用设备锁。
internal sealed class HaloDesk(HaloDeskOptions options, Func<HaloPlace, CancellationToken, Task<HaloWeather>>? fetch = null)
{
    private readonly object _gate = new();
    private HaloDeskOptions _options = options;
    private HaloTimer? _timer;
    private HaloWeather? _weather;
    private long _next;
    private CancellationTokenSource? _request;
    private string? _failure;
    private DateTimeOffset? _updated;
    private long _batteryAt;
    private int? _battery;
    private readonly HaloSensors _sensors = new();
    private HaloMeeting[] _meetings = [];
    public void Agenda(HaloMeeting[] items) { lock (_gate) _meetings = items; }
    public int Meetings { get { lock (_gate) return _meetings.Length; } }

    internal HaloReading[] RecentReadings(long now) { lock (_gate) return _sensors.Recent(now); }
    public HaloDeskOptions Options { get { lock (_gate) return _options; } }
    public HaloTimer? Timer { get { lock (_gate) return _timer; } }
    private DateTime? _ended;
    private bool _acknowledged;
    public void SetTimer(HaloTimer? timer)
    {
        lock (_gate)
        {
            _timer = timer;
            _ended = null;
            _acknowledged = false;
        }
    }

    // 在首次观察时按单调时间推回到点时刻；无需后台唤醒，也不依赖设置页或音响连接。
    public DateTime? Completion(DateTime local, long now, bool dismiss = false)
    {
        lock (_gate)
        {
            if (_acknowledged || _timer is not { } timer || !timer.Done(now)) return null;
            _ended ??= local.AddMilliseconds(timer.Start + timer.Duration - now);
            _acknowledged = dismiss;
            return _ended;
        }
    }

    public void Configure(HaloDeskOptions value)
    {
        lock (_gate)
        {
            if (value.Place != _options.Place)
            {
                _request?.Cancel();
                _request = null;
                _weather = null;
                _next = 0;
                _failure = null;
                _updated = null;
            }
            if (_options != value) _sensors.Reset();
            _options = value;
        }
    }

    internal HaloWeather? CurrentWeather(HaloPlace place, long utc)
    {
        lock (_gate) return place == _options.Place && _weather?.Fresh(utc) == true ? _weather : null;
    }
    public string WeatherStatus(long utc)
    {
        lock (_gate)
        {
            if (_options.Place == null) return "天气已关闭";
            var report = _weather?.Fresh(utc) == true ? _weather.Caption : _weather != null ? "读数已过期" : "";
            if (_updated != null) report += $" · {_updated.Value.ToLocalTime():HH:mm:ss} 更新";
            var status = _request != null ? "正在更新" : _failure != null ? $"更新失败 · {_failure}" : report == "" ? "等待更新" : "";
            return $"{_options.Place.Label}  {report}  {status}".Trim();
        }
    }

    public Task RefreshAsync(long now, bool force = false)
    {
        lock (_gate)
        {
            if (_options.Place is not { } place || _request != null || !force && now < _next) return Task.CompletedTask;
            _request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            return UpdateAsync(place, _request);
        }
    }

    private async Task UpdateAsync(HaloPlace place, CancellationTokenSource request)
    {
        HaloWeather? weather = null;
        string failure = "天气数据已过期";
        try
        {
            var load = fetch ?? HaloWeather.GetAsync;
            weather = await Task.Run(() => load(place, request.Token), request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { failure = "请求超时"; }
        catch (System.Net.Http.HttpRequestException ex)
        {
            // 异常消息里可能含城市坐标，只显示状态码和可操作原因。
            failure = ex.StatusCode switch
            {
                System.Net.HttpStatusCode.TooManyRequests => "请求过多，请稍后重试",
                null => "无法连接天气服务，请检查网络",
                _ => $"天气服务返回 {(int)ex.StatusCode.Value}"
            };
        }
        catch (Exception) { failure = "天气数据格式异常"; }
        finally
        {
            lock (_gate)
            {
                if (_request == request)
                {
                    _request = null;
                    _failure = weather?.Fresh(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) == true ? null : failure;
                    if (_failure == null)
                    {
                        _weather = weather;
                        _updated = DateTimeOffset.Now;
                    }
                    _next = Environment.TickCount64 + (_failure != null ? 300_000 : 1_800_000);
                }
                request.Dispose();
            }
        }
    }

    public HaloDeskPages Snapshot(DateTime local, long now, long utc, bool includePages, Func<int?>? battery = null, HaloClockTheme? theme = null)
    {
        lock (_gate)
        {
            var timer = _timer?.Read(now);
            if (!includePages) return new(timer, null, null, null, null);
            if (_options.Battery && theme?.Selected(6) != false && now >= _batteryAt)
            {
                _batteryAt = now + 30_000;
                _battery = battery?.Invoke();
            }
            return new(timer, _weather?.Fresh(utc) == true ? _weather.Caption : null,
                _options.Event(DateOnly.FromDateTime(local)),
                _options.Uptime ? FormattableString.Invariant($"开机 {now / 3600000}h{now / 60000 % 60:00}") : null,
                _options.Battery && _battery is >= 0 and <= 100 ? $"电量 {_battery}%" : null,
                HaloMeeting.Next(_meetings, local),
                _options.Rain && _weather?.Fresh(utc) == true && _weather.Rain is int chance ? $"3h 降水 {chance}%" : null,
                _sensors.Sample(now, theme == null ? _options : _options.ForTheme(theme)), _options.Template,
                _options.TemperatureRange && _weather?.Fresh(utc) == true && utc < _weather.RangeUntil ? _weather.Range : null, _options.Pair);
        }
    }
}
