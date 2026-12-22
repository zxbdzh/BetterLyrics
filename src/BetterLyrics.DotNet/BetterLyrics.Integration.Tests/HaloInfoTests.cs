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
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void ExtendedPagesPreserveWidthsAndPinnedIdentity(int face)
    {
        var home = new HaloClockHome { Computer = (100,100), Desk = new(null,null,null,null,null,"全天 日程","3h 降水 30%",["GPU 33%", "显存 4G"],1) };
        var theme = new HaloClockTheme(Date:true, Computer:true) { Face = face, Desk = true };
        foreach (var caption in new[]{"CPU 100% 内存 100%", "全天", "降水", "GPU 33%"})
        {
            var frame = home.Render(theme, Morning, 100);
            Assert.Contains(caption, frame);
            Assert.True(Protocol.FitsSinglePacket(frame));
            Assert.InRange(Protocol.DisplayWidth(frame),1,32);
            if (caption == "GPU 33%") break;
            home.Next(100);
        }
        home.Pin();
        home.Desk = home.Desk with { Meters = ["显存 8G"] };
        Assert.DoesNotContain("显存", home.Render(theme, Morning, 200));
    }

    [Fact]
    public void UnsupportedPowerAndLegacySettingsDoNotOptIn()
    {
        Assert.Null(HaloSensors.Power("鼠标", 255, false));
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
    public void CalendarStopsAfterOneExtraByteEvenWithoutLengthCheck()
    {
        using var file = new MemoryStream(new byte[900000]);
        Assert.Throws<InvalidDataException>(() => HaloMeeting.Read(file, Morning, true));
        Assert.Equal(524289, file.Position);
    }
}
