using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using System.Text.Json;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloDeskTests
{
    private static readonly DateTime Today = new(2026, 12, 22, 10, 30, 0);

    [Fact]
    public void CountdownPausesRoundsUpAndClearsWithoutPolling()
    {
        var timer = new HaloTimer(500, null, 60_000);
        Assert.Equal("倒计时 00:01:00", timer.Read(501));
        timer = timer.Toggle(1000);
        Assert.Equal("暂停 00:01:00", timer.Read(15000));
        timer = timer.Toggle(21000);
        Assert.Equal("倒计时 00:00:01", timer.Read(80499));
        Assert.Equal("时间到", timer.Read(80500));
        Assert.Null(timer.Read(90500));
        Assert.Equal("秒表 25:00:00", new HaloTimer(0, null, 0).Read(90000000));
    }

    [Fact]
    public void TimerTemporarilyTakesTheIdleClockOnly()
    {
        var clock = new HaloClockSettings { Enabled = true };
        var settings = new HaloPixelBarSettings { ClockHome = clock };
        using var preview = new HaloScreenSimulator(settings, clock, [], HaloPreviewScene.Day, 0);
        preview.Home.Desk = new("秒表 00:00:01", null, null, null, null);
        Assert.Contains("秒表", preview.Render(Today, 1000).Text);
        Assert.False(preview.Home.CanAdvance);
        preview.Home.Desk = default;
        Assert.Contains("CPU", preview.Render(Today, 2000).Text);
    }

    [Fact]
    public void TimerUsesTheCurrentClockFaceAndRestoresPinnedPage()
    {
        var home = new HaloClockHome { Desk = new(null, "晴 25°C", "生日今天", null, null) };
        var face = new HaloClockTheme(Date: true) { Desk = true, Face = 2 };
        Assert.Contains("晴", home.Render(face, Today, 0));
        home.Next(1);
        home.Pin();
        home.Desk = home.Desk with { Timer = "倒计时 99:59:59" };
        var text = home.Render(face, Today.AddHours(4), 1000);
        Assert.Equal("02:30PM  倒计时 99:59:59", text);
        Assert.InRange(Protocol.DisplayWidth(text), 1, Protocol.LineCells);
        home.Desk = home.Desk with { Timer = null };
        Assert.Contains("生日今天", home.Render(face, Today.AddHours(4), 12_000));
    }

    [Fact]
    public void PersonalPagesOptInSeparatelyAndExpireWithoutLosingPinnedMeaning()
    {
        var home = new HaloClockHome { Desk = new(null, "多云 -12°C", "生日-123456天", "开机 25h12", "电量 89%") };
        var theme = new HaloClockTheme(Date: true);
        Assert.DoesNotContain("多云", home.Render(theme, Today, 0));
        theme = theme with { Desk = true };
        Assert.Contains("多云", home.Render(theme, Today, 10));
        home.Pin();
        home.Desk = home.Desk with { Weather = null };
        Assert.DoesNotContain("生日", home.Render(theme, Today, 200));
        home.Next(201);
        foreach (var page in new[] { "生日-123456天", "开机", "电量" })
        {
            var text = home.Render(theme, Today, 202);
            Assert.Contains(page, text);
            Assert.InRange(Protocol.DisplayWidth(text), 1, 32);
            Assert.True(Protocol.FitsSinglePacket(text));
            home.Next(203);
        }
    }

    [Fact]
    public void LocalOptionsRoundTripAndLeapDayClamps()
    {
        var settings = new HaloDeskOptions(new("上海", 31, 121), new(2024, 2, 29), "开学", true);
        Assert.Equal(settings, HaloDeskOptions.Decode(settings.Encode()));
        Assert.Equal("开学今天", settings.Event(new(2025, 2, 28)));
        Assert.Equal("开学-1天", settings.Event(new(2028, 2, 28)));
        Assert.Equal("开学+1天", (settings with { Annual = false }).Event(new(2024, 3, 1)));
        Assert.False((settings with { Label = "不允许太长" }).Valid());
        Assert.Equal(new HaloDeskOptions(), HaloDeskOptions.Decode("{"));
    }

    [Fact]
    public async Task CitySearchRetriesOnlyMissingCityNamesWithASuffix()
    {
        var queries = new List<string>();
        Task<HaloPlace[]> Search(string name, CancellationToken token)
        {
            queries.Add(name);
            return Task.FromResult<HaloPlace[]>(name is "广州" or "北京市" ? [new(name, 30, 110)] : []);
        }

        Assert.Equal("广州", Assert.Single(await HaloWeather.SearchAsync("广州市", default, Search)).Label);
        Assert.Equal("北京市", Assert.Single(await HaloWeather.SearchAsync("北京市", default, Search)).Label);
        Assert.Empty(await HaloWeather.SearchAsync("沙市", default, Search));
        Assert.Empty(await HaloWeather.SearchAsync("未知地点", default, Search));
        Assert.Equal(["广州市", "广州", "北京市", "沙市", "未知地点"], queries);
    }

    [Fact]
    public void OnlyValidPlacesAndRecentWeatherAppear()
    {
        var places = HaloWeather.ParsePlaces("""{"results":[{"name":"bad","latitude":91,"longitude":1},{"name":"温州","admin1":"浙江","latitude":27,"longitude":120}]}""");
        Assert.Equal("温州 · 浙江", Assert.Single(places).Label);
        var weather = HaloWeather.Parse("""{"current":{"time":9000,"temperature_2m":-1.9,"weather_code":85}}""");
        Assert.Equal("阵雪 -2°C", weather.Caption);
        Assert.True(weather.Fresh(9000));
        Assert.False(weather.Fresh(8000));
        Assert.False(weather.Fresh(14401));
        Assert.Throws<JsonException>(() => HaloWeather.Parse("""{"current":{"time":1,"temperature_2m":24,"weather_code":-1}}"""));
    }

    [Fact]
    public async Task WeatherStatusExplainsTimeoutRateLimitAndExpiredReadings()
    {
        int attempt = 0;
        var desk = new HaloDesk(new(Place: new("测试", 1, 2)), (_, _) => ++attempt switch
        {
            1 => throw new OperationCanceledException(),
            2 => throw new HttpRequestException("secret", null, System.Net.HttpStatusCode.TooManyRequests),
            _ => Task.FromResult(new HaloWeather(1, "旧读数"))
        });
        foreach (var message in new[] { "请求超时", "请求过多", "数据已过期" })
        {
            await desk.RefreshAsync(1000, force: true);
            Assert.Contains(message, desk.WeatherStatus(10000));
            Assert.DoesNotContain("secret", desk.WeatherStatus(10000));
        }
    }

    [Fact]
    public async Task WeatherFailureKeepsOnlyFreshReadingsAndDoesNotHideOtherPages()
    {
        var clock = Environment.TickCount64;
        var utc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var attempts = 0;
        var desk = new HaloDesk(new(new("测试", 1, 2), new(2026, 12, 23), "出发", Battery: true), (_, _) =>
            ++attempts == 1 ? Task.FromResult(new HaloWeather(utc, "晴")) : throw new HttpRequestException());
        await desk.RefreshAsync(clock);
        await desk.RefreshAsync(clock + 1_000);
        Assert.Equal(1, attempts);
        await desk.RefreshAsync(clock + 1_900_000);
        Assert.Equal(2, attempts);
        var before = desk.Snapshot(Today, clock, utc + 1900, true, () => null);
        Assert.Equal("晴", before.Weather);
        Assert.Null(before.Battery);
        Assert.Equal("出发-1天", before.Event);
        Assert.Contains("更新失败", desk.WeatherStatus(utc + 1900));
        Assert.Contains("检查网络", desk.WeatherStatus(utc + 1900));
        Assert.Equal("晴", desk.CurrentWeather(new("测试", 1, 2), utc)?.Caption);
        Assert.Null(desk.CurrentWeather(new("另一个城市", 2, 1), utc));
        await desk.RefreshAsync(clock + 1901_000, force: true);
        Assert.Equal(3, attempts);
        var tomorrow = desk.Snapshot(Today.AddDays(1), clock + 100_000, utc + 6000, true, () => 255);
        Assert.Null(tomorrow.Weather);
        Assert.Null(tomorrow.Battery);
        Assert.Equal("出发今天", tomorrow.Event);
    }

    [Fact]
    public async Task ChangingPlaceRejectsOldRequestAndLimitsRefreshes()
    {
        var stale = new TaskCompletionSource<HaloWeather>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var utc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var desk = new HaloDesk(new(), (place, _) =>
        {
            calls++;
            if (place.Label == "旧") { entered.SetResult(); return stale.Task; }
            return Task.FromResult(new HaloWeather(utc, "雨"));
        });
        await desk.RefreshAsync(0);
        Assert.Equal(0, calls);
        desk.Configure(new(new("旧", 0, 0)));
        var first = desk.RefreshAsync(1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        desk.Configure(new(new("新", 1, 2), Battery: true, Uptime: true));
        await desk.RefreshAsync(2);
        stale.SetResult(new(utc, "晴"));
        await first;
        await desk.RefreshAsync(3);
        Assert.Equal(2, calls);
        var snapshot = desk.Snapshot(Today, 60000, utc, true, () => 45);
        Assert.Equal("雨", snapshot.Weather);
        Assert.Equal("电量 45%", snapshot.Battery);
        Assert.Equal("开机 0h01", snapshot.Uptime);
        Assert.Null(desk.Snapshot(Today, 70000, utc + 6000, true).Weather);
        Assert.Null(desk.Snapshot(Today, 70000, utc, false).Battery);
        desk.Configure(new());
        Assert.Null(desk.Snapshot(Today, 70000, utc, true).Weather);
    }

    [Fact]
    public void CustomOrderKeepsStableSlotsAndConsecutivePhrases()
    {
        var home = new HaloClockHome { Computer = (12, 34), Desk = new(null, "晴", null, null, null) };
        home.SetPhrases(["甲", "乙"]);
        var theme = new HaloClockTheme(false, true, true) { Desk = true, Order = "3712456", Hidden = 1 };
        Assert.EndsWith("晴", home.Render(theme, Today, 0));
        Assert.Contains("4 页 · 一轮 20 秒 · 下一页 短句", home.RotationSummary());
        home.Pin();
        home.Desk = default;
        Assert.Equal("10:30", home.Render(new(), Today, 6000));
        home.Next(6000);
        Assert.EndsWith("甲", home.Render(new(), Today, 6000));
        home.Next(6100);
        Assert.EndsWith("乙", home.Render(new(), Today, 6100));
        home.Next(6200);
        Assert.EndsWith("内存 34%", home.Render(new(), Today, 6200));
        home.Auto();
        Assert.EndsWith("CPU 12%", home.Render(theme with { Order = "1111111", Hidden = 0 }, Today, 6300));
    }

    [Fact]
    public void CompletionPersistsWithoutPollingUntilClearedOrRestarted()
    {
        var desk = new HaloDesk(new());
        desk.SetTimer(new(0, null, 5000));
        Assert.Null(desk.Completion(Today, 4999));
        Assert.Equal(Today.AddSeconds(-15), desk.Completion(Today, 20000));
        Assert.Equal(Today.AddSeconds(-15), desk.Completion(Today.AddMinutes(1), 80000, true));
        Assert.Null(desk.Completion(Today.AddMinutes(2), 140000));
        desk.SetTimer(new(0, null, 2000));
        Assert.Equal(Today, desk.Completion(Today, 2000));
        desk.SetTimer(new(2001, null, 0));
        Assert.Null(desk.Completion(Today, 4000));
    }

    [Theory]
    [InlineData(0, "正在显示")]
    [InlineData(1, "正在显示")]
    [InlineData(2, "还差 0.25 秒")]
    [InlineData(3, "即将失效")]
    [InlineData(4, "正在显示")]
    public void ReminderScenariosExplainOriginalDecision(int sample, string reason)
    {
        using var screen = new HaloScreenSimulator(new(), new(), [], HaloPreviewScene.Reminder, 0) { NoticeExample = sample };
        var text = screen.Render(Today, 0).Text;
        Assert.Contains(reason, screen.Home.NoticeReason);
        Assert.Equal(sample is 0 or 1 or 4, text.Contains("待处理"));
    }

    [Fact]
    public void PreOrderClockJsonKeepsSwitchesAndNewListsRoundTripIndependently()
    {
        const string old = """{"Day":{"Computer":true,"RotationSeconds":11},"Night":{"Phrases":true}}""";
        var clock = JsonSerializer.Deserialize<HaloClockSettings>(old)!;
        Assert.Equal(new HaloClockTheme(Computer: true) { RotationSeconds = 11 }, clock.Day);
        Assert.Equal(new HaloClockTheme(Phrases: true), clock.Night);
        var changed = clock with { Night = clock.Night with { Order = "7123456", Hidden = 2 } };
        Assert.Equal(changed, JsonSerializer.Deserialize<HaloClockSettings>(JsonSerializer.Serialize(changed)));
        Assert.Equal(HaloClockTheme.DefaultOrder, (clock.Day with { Order = "1234560" }).Order);
    }
}
