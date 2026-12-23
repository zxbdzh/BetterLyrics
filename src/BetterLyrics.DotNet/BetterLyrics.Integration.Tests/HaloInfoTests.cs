using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloInfoTests
{
    private static readonly DateTime Morning = new(2026,12,22,9,0,0);
    private const string Calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\nBEGIN:VEVENT\r\nUID:1\r\n" +
        "DTSTART:20261222T110000\r\nDTEND:20261222T120000\r\nSUMMARY:保密信息\r\nRRULE:FREQ=DAILY;COUNT=3\r\n" +
        "EXDATE:20261223T110000\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    [Fact]
    public void CalendarSkipsExceptionsAndDropsTitlesByDefault()
    {
        var list = HaloMeeting.Import(Calendar, Morning, false);
        Assert.Equal(2, list.Length);
        Assert.Equal("11:00 日程", HaloMeeting.Next(list, Morning));
        Assert.Null(HaloMeeting.Next(list, Morning.AddDays(1)));
        Assert.Equal("进行中 日程", HaloMeeting.Next(list, Morning.AddDays(2).AddHours(2)));
        Assert.Null(HaloMeeting.Next(list, Morning.AddHours(3)));
        Assert.Equal("11:00 保密信息", HaloMeeting.Next(HaloMeeting.Import(Calendar, Morning, true), Morning));
        Assert.Throws<InvalidDataException>(() => HaloMeeting.Import(Calendar.Replace("DAILY", "SECONDLY"), Morning, false));
    }

    [Fact]
    public void TimerCrossesBreakAndPausesWithoutPolling()
    {
        var t = new HaloTimer(50, null, 7200000, true);
        Assert.Equal("专注 1/4 25:00", t.Read(50));
        Assert.Equal("休息 1/4 05:00", t.Read(1500050));
        t = t.Toggle(1500150).Toggle(1501150);
        Assert.Equal("专注 2/4 25:00", t.Read(1801050));
        Assert.Equal("休息 4/4 00:01", t.Read(7201049));
        Assert.True(t.Done(7201050));
    }

    [Fact]
    public void OptionalForecastRequiresThreeValidFutureValues()
    {
        const string report = """{"current":{"time":9000,"temperature_2m":12,"weather_code":2},"hourly":{"time":[7200,10800,14400,18000,21600],"precipitation_probability":[85,10,50,23,90]}}""";
        Assert.Equal(50, HaloWeather.Parse(report).Rain);
        Assert.Null(HaloWeather.Parse(report.Replace(",50,", ",null,")).Rain);
        Assert.Null(HaloWeather.Parse(report.Replace("14400", "10800")).Rain);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void ExtendedPagesPreserveWidthsAndPinnedIdentity(int face)
    {
        var home = new HaloClockHome { Computer = (100,100), Desk = new(null,null,null,null,null,"全天 日程","3h 降水 30%",[new(HaloMeter.Gpu, "GPU 33%"), new(HaloMeter.Memory, "显存 4G")],1) };
        var theme = new HaloClockTheme(Date:true, Computer:true) { Face = face, Desk = true };
        foreach (var caption in new[]{"CPU 100%", "内存 100%", "全天", "降水", "GPU 33%"})
        {
            var frame = home.Render(theme, Morning, 100);
            Assert.Contains(caption, frame);
            Assert.True(Protocol.FitsSinglePacket(frame));
            Assert.InRange(Protocol.DisplayWidth(frame),1,32);
            if (caption == "GPU 33%") break;
            home.Next(100);
        }
        home.Pin();
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Memory, "显存 8G")] };
        Assert.DoesNotContain("显存", home.Render(theme, Morning, 200));
    }

    [Fact]
    public void UnsupportedPowerAndLegacySettingsDoNotOptIn()
    {
        Assert.Null(HaloSensors.Power("鼠标", 255, false));
        Assert.Equal("鼠标 45% 充电", HaloSensors.Peripheral(["Input.Mouse"], (byte)45, (byte)60, (byte)1));
        Assert.Equal("耳机 26%", HaloSensors.Peripheral(["Audio.Headset"], (byte)255, (byte)26, null));
        Assert.Equal("手柄 80%", HaloSensors.Peripheral(["Gaming.Gamepad"], (byte)80, null, false));
        Assert.Null(HaloSensors.Peripheral(["Computer"], (byte)45, null, true));
        Assert.Equal("鼠标 32% 充电", HaloSensors.Power("鼠标",32,true));
        Assert.Equal("1M", HaloSensors.Rate(1048576));
        var old = HaloDeskOptions.Decode("{\"Battery\":true}");
        Assert.False(old.Peripherals || old.Hardware || old.Game || old.Rain);
        Assert.True(old.Battery);
        var updated = old with { Peripherals=true, Hardware=true, Template=2 };
        Assert.Equal(updated, HaloDeskOptions.Decode(updated.Encode()));
    }

    [Theory]
    [InlineData(0,3, true)]
    [InlineData(1,5, true)]
    [InlineData(0,5, false)]
    [InlineData(1,4, false)]
    [InlineData(0,6, false)]
    public void TaskSignalIsOptInAndLimited(int count,int signal,bool valid)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path,$$"""{"at":1000,"version":2,"count":{{count}},"latest":0,"signal":{{signal}} }""");
            Assert.Equal(valid, HaloWaitSnapshot.Read(path)?.Signal == signal);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SignalNeverStaysOnAfterExpiryAndWaitRepeatsGently()
    {
        Assert.Empty(HaloStrip.Signal(-1, 100));
        Assert.Empty(HaloStrip.Signal(1, 5000));
        Assert.NotEmpty(HaloStrip.Signal(5, 1000));
        Assert.Empty(HaloStrip.Signal(5, 9000));
        Assert.NotEmpty(HaloStrip.Signal(5, 61000));
        Assert.False(new HaloWaitSnapshot(1,0,0,3).Fresh(8001));
    }

    [Fact]
    public async Task CalendarFileDecodesChineseWithBomAndRejectsMalformedUtf8()
    {
        var utf8 = System.Text.Encoding.UTF8;
        using var valid = new MemoryStream([.. utf8.GetPreamble(), .. utf8.GetBytes(Calendar)]);
        var items = await HaloMeeting.ReadAsync(valid, Morning, true, default);
        Assert.Equal("11:00 保密信息", HaloMeeting.Next(items, Morning));
        using var broken = new MemoryStream([.. utf8.GetBytes(Calendar), 0xC2]);
        await Assert.ThrowsAsync<System.Text.DecoderFallbackException>(() => HaloMeeting.ReadAsync(broken, Morning, true, default));
    }

    [Fact]
    public async Task CalendarStopsAfterOneExtraByteEvenWithoutLengthCheck()
    {
        using var file = new MemoryStream(new byte[900000]);
        await Assert.ThrowsAsync<InvalidDataException>(() => HaloMeeting.ReadAsync(file, Morning, true, default));
        Assert.Equal(524289, file.Position);
    }

    [Fact]
    public void DailyRangeExpiresAtDestinationMidnightAndIgnoresInvalidTemperatures()
    {
        const string report = """{"current":{"time":86399,"temperature_2m":12,"weather_code":2},"daily":{"time":[0,86400],"temperature_2m_min":[-4.4],"temperature_2m_max":[17.7]}}""";
        var result = HaloWeather.Parse(report);
        Assert.Equal("今日 -4~18°C", result.Range);
        Assert.Equal(86400, result.RangeUntil);
        Assert.Null(HaloWeather.Parse(report.Replace("86399", "86400")).Range);
        Assert.Null(HaloWeather.Parse(report.Replace("17.7", "null")).Range);
        Assert.Null(HaloWeather.Parse(report.Replace("17.7", "-10")).Range);
        Assert.Null(new HaloDeskPages(null, null, null, null, null).Range);
    }

    [Fact]
    public void SameKindPeripheralsKeepSeparateReadingsAndPinsAcrossReordering()
    {
        var sensors = new HaloSensors();
        var home = new HaloClockHome();
        var theme = new HaloClockTheme { Desk = true };
        home.Desk = new(null, null, null, null, null, Meters:
            [new(HaloMeter.Battery, sensors.Numbered("A", "鼠标 44%")), new(HaloMeter.Battery, sensors.Numbered("B", "鼠标 87%"))]);
        Assert.Contains("鼠标1 44%", home.Render(theme, Morning, 100));
        home.Next(110);
        Assert.Contains("鼠标2 87%", home.Render(theme, Morning, 110));
        home.Pin();
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Battery, sensors.Numbered("B", "鼠标 86%")), new(HaloMeter.Battery, sensors.Numbered("A", "鼠标 43%"))] };
        Assert.Contains("鼠标2 86%", home.Render(theme, Morning, 120));
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Battery, sensors.Numbered("A", "鼠标 43%"))] };
        Assert.DoesNotContain("鼠标", home.Render(theme, Morning, 130));
    }

    [Fact]
    public void TemperatureRangeObeysTheWeatherSwitchAndRotatesOnce()
    {
        var home = new HaloClockHome { Desk = new(null, "阴 13°C", null, null, null, Range: "今日 9~14°C") };
        var theme = new HaloClockTheme { Desk = true };
        Assert.Contains("阴", home.Render(theme, Morning, 100));
        home.Next(110);
        Assert.Contains("今日", home.Render(theme, Morning, 110));
        home.Next(120);
        Assert.Contains("阴", home.Render(theme, Morning, 120));
        Assert.Equal("09:00", home.Render(theme with { Hidden = 1 << 2 }, Morning, 130));
    }

    [Fact]
    public void MeterOrderHidesByCategoryAndPreservesDeviceOrderAndConsent()
    {
        var old = HaloDeskOptions.Decode("{\"Hardware\":true}");
        Assert.Null(old.MeterPlan);
        var plan = new HaloMeterPlan().Change(0, "Hide", out _).Change(2, "Up", out var index);
        Assert.Equal(1, index);
        var saved = old with { MeterPlan = plan };
        Assert.Equal(saved, HaloDeskOptions.Decode(saved.Encode()));
        Assert.False(saved.Peripherals);
        Assert.False(saved.Game);
        var result = plan.Arrange([(HaloMeter.Battery,"鼠标2 15%"), (HaloMeter.Network,"下 1M 上2M/s"),
            (HaloMeter.Disk,"读 3M 写1M/s"), (HaloMeter.Battery,"鼠标1 45%"), (HaloMeter.Gpu,"GPU 20%")]);
        Assert.Equal(new[] { "GPU 20%", "读 3M 写1M/s", "鼠标2 15%", "鼠标1 45%" }, result.Select(r => r.Page));
        Assert.False((saved with { MeterPlan = new("012345677") }).Valid());
        Assert.False((saved with { MeterPlan = new(Hidden: 512) }).Valid());
        Assert.Equal(new HaloMeterPlan(), plan.Change(-1, "Reset", out _));
    }

    [Fact]
    public void ReorderedMetersAdvanceRelativeToTheVisibleDeviceAndNeverPinPlayerSlots()
    {
        var home = new HaloClockHome { Desk = new(null, null, null, null, null, Meters: [new(HaloMeter.Battery, "鼠标1 33%"), new(HaloMeter.Battery, "鼠标2 18%")]) };
        var theme = new HaloClockTheme { Desk = true };
        home.Render(theme, Morning, 0);
        home.Next(1);
        home.Pin();
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Battery, "鼠标2 17%")] };
        Assert.False(home.CanAdvance);
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Battery, "鼠标2 17%"), new(HaloMeter.Battery, "键盘1 77%"), new(HaloMeter.Controller, "XInput1 低")] };
        Assert.True(home.CanAdvance);
        home.Next(2);
        Assert.Contains("键盘", home.Render(theme, Morning, 3));
        Assert.True(home.Pinned);
        home.Next(4);
        Assert.Contains("XInput1", home.Render(theme, Morning, 5));
        Assert.False(home.Pinned);
        home.Pin();
        Assert.False(home.Pinned);
        home.Next(6);
        Assert.True(home.CanPin);
        Assert.Contains("鼠标2", home.Render(theme, Morning, 7));
    }

    [Fact]
    public async Task CalendarBudgetsApplyBeforeFilteringAndCancellationPreventsPublication()
    {
        var dense = Calendar.Replace("DAILY;COUNT=3", "HOURLY;BYMINUTE=0,10,30");
        Assert.Throws<InvalidDataException>(() => HaloMeeting.Import(dense, Morning, false));
        Assert.Throws<InvalidDataException>(() => HaloMeeting.Import(Calendar.Replace("COUNT=3", "COUNT=999999"), Morning, false));
        string cancelled = Calendar.Replace("SUMMARY:保密信息", "STATUS:CANCELLED").Replace("DAILY;COUNT=3", "HOURLY;BYMINUTE=0,30");
        Assert.Throws<InvalidDataException>(() => HaloMeeting.Import(cancelled, Morning, false));
        var tooMany = "RDATE:" + string.Join(",\r\n ", Enumerable.Repeat("20261222T100000", 1025));
        Assert.Throws<InvalidDataException>(() => HaloMeeting.Import(Calendar.Replace("EXDATE:20261223T110000", tooMany), Morning, false));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Calendar));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HaloMeeting.ReadAsync(stream, Morning, true, new(true)));
        Assert.Equal(0, stream.Position);
        Assert.Equal(30, HaloMeeting.Import(Calendar.Replace(";COUNT=3", ""), Morning, true).Length);
    }

    [Fact]
    public void PixelCalendarRollsOverAtMidnightAndHasTextForAccessibility()
    {
        var settings = new HaloPixelBarSettings();
        using var screen = new HaloScreenSimulator(settings, new(), [], HaloPreviewScene.PixelClock, 0);
        var start = new DateTime(2028, 2, 29, 23, 59, 59);
        var last = screen.Render(start, 0);
        var next = screen.Render(start.AddSeconds(1), 1000);
        Assert.Equal("23:59:59  02/29", last.Text);
        Assert.Equal("00:00:00  03/01", next.Text);
        Assert.False(last.Pixels!.Empty);
        Assert.True(next.Pixels![151, 20]);
        Assert.NotEqual(HaloPixels.Encode([last.Pixels], 100), HaloPixels.Encode([next.Pixels], 100));
        Assert.False(settings.Enable || screen.Home.CanAdvance);
    }

    [Fact]
    public void AnalogHandFollowsLocalSecondsEvenAfterSkippingTicks()
    {
        var noon = Morning.Date.AddHours(12);
        var before = HaloPixelClock.Draw(noon, 1, false);
        var after = HaloPixelClock.Draw(noon.AddSeconds(15), 1, false);
        Assert.Equal("12:00:15", after.Text);
        Assert.False(before.Pixels![46, 15]);
        Assert.True(after.Pixels![46, 15]);
        Assert.True(after.Pixels[35, 5]);
    }

    [Fact]
    public void MountainFaceUsesTheDraftScheduleAndFallsBackIfInvalid()
    {
        var clock = new HaloClockSettings { DayStart = TimeSpan.FromHours(18), NightStart = TimeSpan.FromHours(9) };
        using var screen = new HaloScreenSimulator(new(), clock, [], HaloPreviewScene.PixelClock, 0) { PixelFace = 2 };
        var day = screen.Render(Morning.AddSeconds(-1), 0);
        var night = screen.Render(Morning, 1000);
        Assert.Equal("08:59 白天", day.Text);
        Assert.Equal("09:00 夜间", night.Text);
        Assert.True(day.Pixels![31, 8]);
        Assert.False(night.Pixels![31, 8]);
        Assert.NotEqual(day.Tint, night.Tint);
        using var invalid = new HaloScreenSimulator(new(), clock with { DayStart = clock.NightStart }, [], HaloPreviewScene.PixelClock, 0) { PixelFace = 2 };
        Assert.Equal("09:00 白天", invalid.Render(Morning, 0).Text);
    }

    [Fact]
    public void CustomPairPersistsOnlyValidChoicesAndDoesNotEnableSources()
    {
        var original = HaloDeskOptions.Decode("{\"Template\":1}");
        Assert.Equal(1, original.Template);
        Assert.Null(original.Pair);
        var options = original with { Template = 3, Pair = new(HaloDeskField.Gpu, HaloDeskField.Agenda) };
        var decoded = HaloDeskOptions.Decode(options.Encode());
        Assert.Equal(options, decoded);
        Assert.False(decoded.Hardware || decoded.Peripherals || decoded.Game);
        Assert.False((options with { Pair = null }).Valid());
        Assert.False((options with { Pair = new(HaloDeskField.Cpu, HaloDeskField.Cpu) }).Valid());
        Assert.False((options with { Pair = new((HaloDeskField)16, HaloDeskField.Cpu) }).Valid());
        Assert.Equal(Enum.GetValues<HaloDeskField>().Length, HaloDeskPair.Labels.Length);
    }

    [Fact]
    public void PeriodChangeReleasesPinnedPageAndStartsTheNewTheme()
    {
        var home = new HaloClockHome { Computer = (18, 62) };
        var day = new HaloClockTheme(Date: true, Computer: true);
        var night = new HaloClockTheme();
        Assert.EndsWith("CPU 18%", home.Render(day, Morning, 0, dayPeriod: true));
        home.Pin();
        Assert.Equal("23:00", home.Render(night, Morning.Date.AddHours(23), 1000, dayPeriod: false));
        Assert.EndsWith("CPU 18%", home.Render(day, Morning, 2000, dayPeriod: true));
    }

    [Fact]
    public void PinnedReadingKeepsItsOwnPageWhenOtherReadingsChange()
    {
        var theme = new HaloClockTheme { Desk = true };
        var home = new HaloClockHome { Desk = new(null, null, null, null, null, Agenda: "全天 日程",
            Meters: [new(HaloMeter.Gpu, "GPU 12%"), new(HaloMeter.Fps, "FPS 70")],
            Template: 3, Pair: new(HaloDeskField.Gpu, HaloDeskField.Agenda)) };
        Assert.Equal("09:00  全天 日程", home.Render(theme, Morning, 0));
        Assert.Contains("3 页", home.RotationSummary());
        home.Pin();
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Fps, "FPS 15"), new(HaloMeter.Gpu, "GPU 4%")] };
        Assert.Equal("09:00  全天 日程", home.Render(theme, Morning, 1));
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Fps, "FPS 15")] };
        Assert.Equal("09:00  全天 日程", home.Render(theme, Morning, 2));
        home.Auto();
        Assert.Equal("09:00  全天 日程", home.Render(theme, Morning, 3));
        home.Next(4);
        Assert.Equal("09:00  FPS 15", home.Render(theme, Morning, 4));
    }

    [Fact]
    public void LegacyPairSplitsIntoSeparatePagesWithoutClipping()
    {
        var theme = new HaloClockTheme { Desk = true, Face = 2 };
        var home = new HaloClockHome { Desk = new(null, "晴 5°C", null, null, null, Agenda: "全天 日程",
            Template: 3, Pair: new(HaloDeskField.Agenda, HaloDeskField.Weather)) };
        Assert.Equal("09:00AM  晴 5°C", home.Render(theme, Morning, 0));
        Assert.True(home.CanAdvance);
        home.Next(1);
        Assert.Equal("09:00AM  全天 日程", home.Render(theme, Morning, 1));
        home.Desk = home.Desk with { Agenda = "进行中 海边散步吧" };
        var longPage = home.Render(theme, Morning, 2);
        Assert.Equal("09:00AM  进行中 海边散步吧", longPage);
        Assert.True(Protocol.FitsSinglePacket(longPage));
        Assert.InRange(Protocol.DisplayWidth(longPage), 1, Protocol.LineCells);
        home.Desk = home.Desk with { Agenda = "全天 日程" };
        Assert.Equal("09:00AM  全天 日程", home.Render(theme, Morning, 3));
        Assert.Equal("09:00AM  全天 日程", home.Render(theme with { Hidden = 4 }, Morning, 4));
        Assert.Equal("09:00AM", home.Render(theme with { Desk = false }, Morning, 5));
    }

    [Fact]
    public void DesktopSimulatorUsesSampleCpuWhileDayAndNightKeepTheirOwnConsent()
    {
        var settings = new HaloPixelBarSettings();
        var pages = new HaloDeskPages(null, null, null, null, "电量 42%", Template: 3,
            Pair: new(HaloDeskField.Battery, HaloDeskField.Cpu));
        using var screen = new HaloScreenSimulator(settings, new(), [], HaloPreviewScene.Desk, 0);
        screen.Home.Desk = pages;
        Assert.EndsWith("CPU 18%", screen.Render(Morning, 0).Text);
        var home = new HaloClockHome { Computer = (45, 68), Desk = pages };
        var theme = new HaloClockTheme { Desk = true };
        Assert.Equal("09:00  电量 42%", home.Render(theme, Morning, 0));
        Assert.DoesNotContain("CPU", home.Render(theme with { Computer = true, Hidden = 1 }, Morning, 1));
        Assert.EndsWith("CPU 45%", home.Render(theme with { Computer = true }, Morning, 2));
        Assert.False(settings.Enable || settings.ClockHome.Enabled);
    }

    [Theory]
    [InlineData(0, "09:00", "全天 晨会A")]
    [InlineData(2, "09:00AM", "全天 会A")]
    public void SeparatePagesKeepTheDateAtTheWidthLimit(int face, string clock, string agenda)
    {
        var theme = new HaloClockTheme(Date: true) { Desk = true, Face = face };
        var home = new HaloClockHome { Desk = new(null, "晴 5°C", null, null, null, Agenda: agenda,
            Template: 3, Pair: new(HaloDeskField.Agenda, HaloDeskField.Weather)) };
        var weather = home.Render(theme, Morning, 0);
        Assert.StartsWith($"{clock}  周二 12/22", weather);
        Assert.EndsWith("晴 5°C", weather);
        Assert.InRange(Protocol.DisplayWidth(weather), 1, Protocol.LineCells);
        Assert.True(Protocol.FitsSinglePacket(weather));
        home.Pin();
        home.Desk = home.Desk with { Weather = "晴 15°C" };
        Assert.EndsWith("晴 15°C", home.Render(theme, Morning, 1));
        home.Auto();
        var first = home.Render(theme, Morning, 3);
        Assert.Contains("12/22", first);
        Assert.EndsWith("晴 15°C", first);
        Assert.True(home.CanAdvance);
        home.Next(4);
        var second = home.Render(theme, Morning, 4);
        Assert.Contains("12/22", second);
        Assert.EndsWith(agenda, second);
        Assert.DoesNotContain("晴", second);
        Assert.EndsWith("晴 15°C", home.Render(theme with { Date = false }, Morning, 5));
        home.Next(6);
        Assert.EndsWith(agenda, home.Render(theme with { Date = false }, Morning, 6));
    }

    [Fact]
    public void LongOngoingMeetingKeepsDateWhenSplitFromWeatherOnTwelveHourClock()
    {
        var theme = new HaloClockTheme(Date: true) { Desk = true, Face = 2 };
        var meeting = new HaloMeeting(Morning.AddMinutes(-10), Morning.AddMinutes(20), "海边散步吧", false);
        var home = new HaloClockHome { Desk = new(null, "晴 5°C", null, null, null, Agenda: HaloMeeting.Next([meeting], Morning),
            Template: 3, Pair: new(HaloDeskField.Agenda, HaloDeskField.Weather)) };
        Assert.EndsWith("晴 5°C", home.Render(theme, Morning, 0));
        home.Next(1);
        var page = home.Render(theme, Morning, 1);
        Assert.Equal("09:00AM  周二 12/22  进行中 日程", page);
        home.Next(2);
        var title = home.Render(theme, Morning, 2);
        Assert.Equal("09:00AM  周二 12/22  海边散步吧", title);
        foreach (var frame in new[] { page, title })
        {
            Assert.InRange(Protocol.DisplayWidth(frame), 1, Protocol.LineCells);
            Assert.True(Protocol.FitsSinglePacket(frame));
        }
        home.Next(3, previous: true);
        Assert.Equal(page, home.Render(theme, Morning, 3));
        home.Next(4);
        home.Pin();
        home.Desk = home.Desk with { Agenda = null };
        Assert.Equal("09:00AM  周二 12/22", home.Render(theme, Morning, 5));
    }

    [Theory]
    [InlineData(0, "09:00")]
    [InlineData(2, "09:00AM")]
    public void BusyComputerAndBothTransferDirectionsKeepTheDate(int face, string clock)
    {
        var theme = new HaloClockTheme(Date: true, Computer: true) { Desk = true, Face = face };
        var network = HaloSensors.Throughput(false, 1023.8 * 1048576, 1023.6 * 1048576);
        var disk = HaloSensors.Throughput(true, 125.8 * 1048576, 121.7 * 1073741824);
        Assert.Equal("下 1024M 上1024M/s", network);
        Assert.Equal("读 126M 写122G/s", disk);
        var home = new HaloClockHome { Computer = (100, 100), Desk = new(null, null, null, null, null,
            Meters: [new(HaloMeter.Network, network), new(HaloMeter.Disk, disk)], Template: 1) };
        foreach (var expected in new[] { "CPU 100%", "内存 100%", "下 1024M/s", "上 1024M/s", "读 126M/s", "写 122G/s" })
        {
            var text = home.Render(theme, Morning, 0);
            Assert.StartsWith($"{clock}  周二 12/22", text);
            Assert.EndsWith(expected, text);
            Assert.InRange(Protocol.DisplayWidth(text), 1, Protocol.LineCells);
            Assert.True(Protocol.FitsSinglePacket(text));
            home.Next(1);
        }
    }
}
