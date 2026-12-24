using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using System.Globalization;
using System.Linq;
using System.Text;
using Xunit;

namespace BetterLyrics.Core.Tests;

public sealed class HaloLayoutTests
{
    private static readonly HaloRow Group = new([new(16, [new(HaloPart.Cpu), new(HaloPart.Memory), new(HaloPart.Waiting)], 4, true, true)]);
    private static string? Value(HaloItem item) => item.Part switch
    {
        HaloPart.Cpu => "CPU 18%", HaloPart.Memory => "内存 62%", HaloPart.Waiting => "待处理 3", _ => null
    };

    [Fact]
    public void SourceUsageIncludesHiddenMembersAndKeepsLocalBindingsSeparate()
    {
        var row = new HaloRow([new(32, [new(HaloPart.Cpu), new(HaloPart.Fps), new(HaloPart.External)], 4)]);
        var layouts = new HaloLayouts(Day: row, Gap: row);
        var clock = HaloClockSettings.Information;
        var uses = HaloLayout.Sources(layouts, clock with { Night = clock.Day }).ToArray();
        var files = uses.Where(u => u.Source == HaloSource.External).ToArray();
        Assert.Equal([HaloScene.Day, HaloScene.Gap], files.Select(u => u.Scene));
        Assert.All(files, u => Assert.Equal(2, u.Slot.Index));
        var bound = files[1].Slot.Replace(new(HaloPart.External, Path: @"C:\data\test.json"));
        Assert.Null(files[0].Slot.Item.Path);
        Assert.Null(files[1].Slot.Item.Path);
        Assert.Null(HaloLayout.MissingSource(bound.Item, new(), false, "", 0));
        Assert.NotNull(HaloLayout.MissingSource(files[0].Slot.Item, new(), false, "", 0));
        Assert.Contains(uses, u => u.Scene == HaloScene.Night && u.Source == HaloSource.Computer);
        Assert.Null(layouts.Night);
    }

    [Fact]
    public void SourceHintsDistinguishSeparatePermissionsAndMissingConfiguration()
    {
        var desk = new HaloDeskOptions();
        string? Missing(HaloPart part) => HaloLayout.MissingSource(new(part), desk, false, "", 0);
        Assert.Null(Missing(HaloPart.Cpu));
        foreach (var part in new[] { HaloPart.Network, HaloPart.Disk, HaloPart.Gpu, HaloPart.VideoMemory, HaloPart.CpuTemperature, HaloPart.GpuTemperature })
            Assert.Contains("开启「硬件与性能」", Missing(part));
        Assert.False(desk.Hardware);
        Assert.Contains("开启「开机时长」", Missing(HaloPart.Uptime));
        Assert.Contains("开启「电脑电量」", Missing(HaloPart.Battery));
        desk = desk with { Hardware = true };
        Assert.Null(Missing(HaloPart.Gpu));
        Assert.Contains("开启「游戏帧率」", Missing(HaloPart.Fps));
        Assert.Contains("开启「外设电量」", Missing(HaloPart.Controller));
        Assert.Contains("开启「外设电量」", Missing(HaloPart.PeripheralBattery));
        Assert.Contains("显示 Herdr 共享的任务阶段", Missing(HaloPart.Phase));
        Assert.Null(Missing(HaloPart.Waiting));
        Assert.Contains("本机短句", Missing(HaloPart.Phrase));
        Assert.Contains("导入 ICS", Missing(HaloPart.Agenda));
        Assert.Contains("天气地点", Missing(HaloPart.Rain));
        desk = desk with { Game = true, Peripherals = true, Place = new("上海", 31, 121),
            MeterPlan = new(Hidden: 1 << (int)HaloMeter.Gpu) };
        Assert.Contains("恢复这些指标", Missing(HaloPart.Gpu));
        Assert.Null(Missing(HaloPart.Fps));
        Assert.Null(Missing(HaloPart.Controller));
        Assert.Null(Missing(HaloPart.Weather));
        Assert.Contains("开启「降水概率」", Missing(HaloPart.Rain));
        Assert.Contains("开启「今日高低温」", Missing(HaloPart.Range));
        desk = desk with { MeterPlan = new(), Rain = true, TemperatureRange = true, Uptime = true, Battery = true };
        foreach (var part in new[] { HaloPart.Gpu, HaloPart.Rain, HaloPart.Range, HaloPart.Uptime, HaloPart.Battery })
            Assert.Null(Missing(part));
    }

    [Fact]
    public void EditingAcrossColumnsPreservesOriginalAndCorrectsDropIndices()
    {
        var original = HaloLayout.Preset(1);
        var cpu = new HaloLayoutEdit(original, 1);
        var grouped = cpu.Place(2, false, 5, before: 0);
        Assert.Equal(1, grouped.Column);
        Assert.Equal(HaloPart.Cpu, grouped.Item.Part);
        Assert.Equal(HaloPart.Memory, grouped.Group.Items[1].Part);
        Assert.Equal(5, grouped.Group.Seconds);
        var last = grouped.Place(1, false, 5, before: 2);
        Assert.Equal(1, last.Index);
        var split = last.Place(0, true, 5);
        Assert.Equal(HaloPart.Cpu, split.Item.Part);
        var changed = split.MoveColumn(3).Replace(new(HaloPart.Waiting));
        Assert.Equal(HaloPart.Waiting, changed.Row.Columns[2].Items[0].Part);
        Assert.Equal(HaloPart.Memory, changed.Row.Columns[1].Items[0].Part);
        Assert.Null(HaloLayout.Error(changed.Row, HaloScene.Day));
        changed = changed.Update(changed.Group with { Width = 12 });
        Assert.Null(HaloLayout.Error(changed.Row, HaloScene.Day));
        Assert.True(HaloLayout.Same(original, HaloLayout.Preset(1)));
        Assert.Same(changed, changed.Place(2, false, 4, HaloPart.Space));
        Assert.Equal(2, changed.Remove().Row.Columns.Length);
    }

    [Fact]
    public void LayoutSelectionAndOverflowNeverMutateConfirmedRow()
    {
        var row = new HaloRow([
            new(8, [new(HaloPart.Time)]), new(8, [new(HaloPart.Weekday), new(HaloPart.Date)], 10),
            new(16, [new(HaloPart.Cpu), new(HaloPart.Waiting)], 5, true, true)
        ]);
        var group = new HaloLayoutEdit(row, 1);
        var chosen = group.Update(group.Group with { Primary = true, Alert = true });
        Assert.False(chosen.Row.Columns[2].Primary);
        Assert.False(chosen.Row.Columns[2].Alert);
        Assert.True(row.Columns[2].Primary && row.Columns[2].Alert);
        var added = chosen.Place(0, true, 5, HaloPart.Time);
        Assert.Equal(4, added.Row.Columns.Length);
        Assert.Null(HaloLayout.Error(added.Row, HaloScene.Day));
        Assert.True(added.Row.Columns[2].Primary && added.Row.Columns[2].Alert);
        Assert.Equal(16, row.Columns[2].Width);
        Assert.Null(HaloLayout.Error(chosen.Row, HaloScene.Day));
    }

    [Fact]
    public void RemovingAMemberAndRemovingItsColumnHaveDifferentScopes()
    {
        var music = new HaloLayoutEdit(new([new(16, [new(HaloPart.Progress)]), Group.Columns[0]]), 1, 1);
        var remaining = music.Remove();
        Assert.Equal(2, remaining.Row.Columns.Length);
        Assert.Equal([HaloPart.Cpu, HaloPart.Waiting], remaining.Group.Items.Select(i => i.Part));
        var progress = music.Remove(wholeColumn: true);
        Assert.Equal(HaloPart.Progress, Assert.Single(progress.Row.Columns).Items.Single().Part);
        Assert.Equal(0, progress.Column);
        Assert.Equal(3, music.Group.Items.Length);
        var only = new HaloLayoutEdit(new([music.Group]), 0, 1);
        Assert.Same(only, only.Remove(wholeColumn: true));
        Assert.Equal(2, only.Remove().Group.Items.Length);
    }

    [Fact]
    public void FullGapCanAddCpuThenRotateWaitingWithoutClippingProgress()
    {
        var row = HaloLayout.Default(HaloScene.Gap, HaloProfile.Default.ClockHome);
        var cpu = new HaloLayoutEdit(row, 1).Place(2, true, 4, HaloPart.Cpu);
        Assert.Equal(3, cpu.Row.Columns.Length);
        Assert.Null(HaloLayout.Error(cpu.Row, HaloScene.Gap));
        var joined = cpu.Place(2, false, 4, HaloPart.Waiting);
        Assert.Equal(HaloPart.Waiting, joined.Item.Part);
        Assert.Equal(2, joined.Group.Items.Length);
        Assert.Null(HaloLayout.Error(joined.Row, HaloScene.Gap));
        Assert.Equal(32, joined.Row.Columns.Sum(c => c.Width));
        Assert.Equal(row.Columns[0], joined.Row.Columns[0]);
        Assert.Equal(24, row.Columns[1].Width);
        Assert.True(HaloLayout.Same(row, HaloLayout.Default(HaloScene.Gap, HaloProfile.Default.ClockHome)));
    }

    [Fact]
    public void NoSpaceToSplitKeepsTheOriginalGroupAndItsBinding()
    {
        var external = new HaloItem(HaloPart.External, Path: "C:/local.json");
        var row = new HaloRow([new(13, [new(HaloPart.Progress)]), new(11, [new(HaloPart.Waiting), external], 4),
            new(8, [new(HaloPart.Cpu)])]);
        var source = new HaloLayoutEdit(row, 1, 1);
        Assert.Same(source, source.Place(3, true, 4));
        Assert.Same(source, source.Place(3, true, 4, HaloPart.Time));
        Assert.Same(external, source.Item);
    }

    [Fact]
    public void SixCellWeatherShowsInFrozenPreviewAndLiveWeekdayRotation()
    {
        var row = new HaloRow([
            new(7, [new(HaloPart.Time)]), new(6, [new(HaloPart.Weekday), new(HaloPart.Weather)], 5),
            new(7, [new(HaloPart.Date)]), new(12, [new(HaloPart.Cpu), new(HaloPart.Memory), new(HaloPart.Waiting)], 5)
        ]);
        var profile = HaloProfile.Default with { Layouts = new(Day: row) };
        var home = new HaloClockHome { Desk = HaloScreenSimulator.ExampleDesk, Computer = (18, 62) };
        var preview = new HaloBoard(home) { PreviewItem = (1, 1) };
        preview.Configure(profile, sample: true);
        var day = new System.DateTime(2026, 6, 18, 14, 36, 0);
        Assert.Equal("14:36  晴26°C06/18  CPU 18%", preview.Render(HaloScene.Day, day, 0));

        var live = new HaloBoard(home);
        live.Configure(profile);
        string At(long ms) => live.Render(HaloScene.Day, day, ms);
        Assert.Contains("周四", At(0));
        Assert.Contains("晴26°C06/18", At(5000));
        Assert.Equal(1, live.VisibleItem(1));
        Assert.Contains("周四", At(10000));
        home.Desk = home.Desk with { Weather = null };
        Assert.Contains("周四", At(15000));
    }

    [Theory]
    [InlineData(10, "多云 -12°C", "多云 -12°C", "多云 -12°C")]
    [InlineData(9, "多云 -12°C", "多云-12°C", "多云-12°C")]
    [InlineData(6, "多云 -12°C", "多云", "-12°C")]
    [InlineData(6, "雪 -100°C", "雪", "-100°C")]
    [InlineData(4, "小雨 -12°C", "小雨", "小雨")]
    [InlineData(4, "小雨 26°C", "小雨", "26°C")]
    public void WeatherKeepsEachTemperatureIntact(int width, string value, string first, string second)
    {
        var row = new HaloRow([new(width, [new(HaloPart.Weather)])]);
        var player = new HaloLayoutPlayer();
        string At(long ms) => player.Render(row, ms, double.PositiveInfinity, _ => value);
        Assert.Equal(first, At(0));
        Assert.Equal(second, At(4000));
        Assert.Equal(first, At(8000));
    }

    [Fact]
    public void SelectingAMemberOnlyOverridesTheSampleAndResumesAfterAFullPeriod()
    {
        var home = new HaloClockHome { Computer = (18, 62) };
        var board = new HaloBoard(home) { PreviewItem = (0, 1) };
        var profile = HaloProfile.Default with { Layouts = new(Day: Group) };
        board.Configure(profile);
        Assert.Equal("CPU 18%", board.Render(HaloScene.Day, default, 0));

        board.Configure(profile, sample: true);
        Assert.Equal("内存 62%", board.Render(HaloScene.Day, default, 1500));
        Assert.Equal(1, board.VisibleItem(0));
        board.PreviewItem = null;
        Assert.Equal("内存 62%", board.Render(HaloScene.Day, default, 5499));
        Assert.Equal("待处理 3", board.Render(HaloScene.Day, default, 5500));
    }
    [Fact]
    public void ScreenSelectionFollowsVisibleItemAcrossMissingDataPagesAndNotice()
    {
        var row = new HaloRow([new(8, [new(HaloPart.Phase), new(HaloPart.Title), new(HaloPart.Cpu)], 4, Alert: true)]);
        var player = new HaloLayoutPlayer();
        static string? Read(HaloItem item) => item.Part == HaloPart.Title ? "一二三四五六" : Value(item);
        Assert.Null(player.VisibleItem(0));
        Assert.Equal("一二三四", player.Render(row, 0, 20000, Read));
        Assert.Equal(1, player.VisibleItem(0));
        Assert.Equal("五六", player.Render(row, 4000, 16000, Read));
        Assert.Equal("五六", player.Render(row, 4000, 16000, Read, preview: (0, 1)));
        Assert.Equal(1, player.VisibleItem(0));
        Assert.Equal("CPU 18%", player.Render(row, 8000, 12000, Read));
        Assert.Equal("", player.Render(row, 8000, 12000, Read, preview: (0, 0)));
        Assert.Null(player.VisibleItem(0));
        Assert.Equal("CPU 18%", player.Render(row, 8000, 12000, Read, preview: (0, 2)));
        Assert.Equal(2, player.VisibleItem(0));
        Assert.Equal("待办", player.Render(row, 8100, 11900, Read, "待办"));
        Assert.Null(player.VisibleItem(0));
        Assert.Null(player.VisibleItem(1));
    }

    [Theory]
    [InlineData(2000, "内存 62%")]
    [InlineData(1999, "CPU 18%")]
    public void AFullTwoSecondsMustRemainAtTheSwitch(long remaining, string expected)
    {
        var player = new HaloLayoutPlayer();
        Assert.Equal("CPU 18%", player.Render(Group, 0, remaining + 4000, Value));
        Assert.Equal(expected, player.Render(Group, 4000, remaining, Value));
        Assert.Equal(expected, player.Render(Group, 4100, remaining - 100, Value));
        player.Restart(false);
        Assert.Equal(expected, player.Render(Group, 4100, remaining - 100, Value));
    }

    [Fact]
    public void HiddenTimeIsNotReadTimeAndCountInPlaceDoesNotBorrow()
    {
        var player = new HaloLayoutPlayer();
        string At(int ms, bool alert) => player.Render(Group, ms, double.PositiveInfinity, Value, alert ? "待处理 4" : null);
        Assert.Equal("待处理 4", At(0, true));
        Assert.Equal("待处理 4", At(4900, true));
        Assert.Equal("CPU 18%", At(5000, false));
        Assert.Equal("CPU 18%", At(8999, false));
        Assert.Equal("内存 62%", At(9000, false));
        Assert.Equal("待处理 3", At(13000, false));
        Assert.Equal("待处理 3", At(13100, true));
        Assert.True(player.WaitingVisible);
        Assert.Equal("CPU 18%", At(17000, false));
        Assert.Equal("待处理 4", At(19000, true));
        Assert.Equal("CPU 18%", At(24000, false));
        Assert.Equal("内存 62%", At(26000, false));
    }

    [Fact]
    public void LateTickKeepsCurrentPageButSeekChoosesThePageForItsOffset()
    {
        var player = new HaloLayoutPlayer();
        Assert.Equal("CPU 18%", player.Render(Group, 0, 6100, Value));
        Assert.Equal("CPU 18%", player.Render(Group, 5500, 600, Value));
        player.Restart(false);
        Assert.Equal("内存 62%", player.Render(Group, 5500, 600, Value));
    }

    [Fact]
    public void NewWaitAtBoundaryMustBeVisibleBeforeNoticeIsConsumed()
    {
        var player = new HaloLayoutPlayer();
        var row = new HaloRow([new(16, [new(HaloPart.Waiting), new(HaloPart.Cpu)], 5, Alert: true)]);
        Assert.Equal("待处理 3", player.Render(row, 0, 30000, Value));
        Assert.Equal("待处理 4", player.Render(row, 5000, 25000,
            item => item.Part == HaloPart.Waiting ? "待处理 4" : Value(item), "待处理 4"));
    }

    [Fact]
    public void TemplatesAreClosedAndOnlyTheChosenSceneMustSupportTheComponent()
    {
        foreach (int index in Enumerable.Range(0, HaloLayout.Presets.Length))
        {
            var row = HaloLayout.Preset(index);
            var json = HaloLayout.Export(row);
            Assert.True(HaloLayout.Same(row, HaloLayout.Import(json)));
            Assert.Null(HaloLayout.Error(row, HaloScene.Gap));
            Assert.NotEmpty(HaloLayout.Example(row, HaloScene.Gap, 9000));
            Assert.Null(HaloLayout.Import(json.Replace("\"Version\":1", "\"Version\":2")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Version\":1", "\"Version\":1,\"Version\":1")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Part\":", "\"Path\":\"C:/private.json\",\"Part\":")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Part\":", "\"SharePhase\":true,\"Part\":")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Part\":", "\"Unused\":null,\"Part\":")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Columns\":[", "\"Columns\":[null,")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Items\":[", "\"Items\":[null,")));
            Assert.Null(HaloLayout.Import(json.Replace("\"Width\":", "\"Width\":100")));
        }
        Assert.NotNull(HaloLayout.Error(HaloLayout.Preset(3), HaloScene.Night));
        Assert.Null(HaloLayout.Import("{"));
        Assert.Null(HaloLayout.Import(new string(' ', 65536) + HaloLayout.Export(Group)));
        Assert.Null(HaloLayout.Import("""{"Version":1,"Columns":[]}"""));
        Assert.Null(HaloLayout.Import("""{"Version":1,"Columns":[{"Width":7,"Items":[{}]}]}"""));
    }

    [Fact]
    public void LegacyEditorPreservesOrderRotationAndVisibility()
    {
        var settings = new HaloClockSettings { Day = new(true, true, true) { Order = "7213456", RotationSeconds = 14, Hidden = 1 } };
        var group = HaloLayout.Default(HaloScene.Day, settings).Columns.Last();
        Assert.Equal(14, group.Seconds);
        Assert.Equal([HaloPart.Phrase, HaloPart.Memory], group.Items.Select(i => i.Part));
        foreach (var scene in Enum.GetValues<HaloScene>())
            Assert.Null(HaloLayout.Error(HaloLayout.Default(scene, settings), scene));
    }

    [Theory]
    [InlineData(@"\\server\share\data.json")]
    [InlineData(@"C:relative.json")]
    [InlineData(@"C:\dir\..\data.json")]
    [InlineData(@"C:\dir\nul.json")]
    [InlineData(@"C:\dir\COM1 .json")]
    [InlineData(@"C:/dir//data.json")]
    [InlineData(@"C:\data.json:more.json")]
    [InlineData("https://example.org/data.json")]
    [InlineData("F:/data.exe")]
    public void FileBindingRejectsNonLocalOrAmbiguousPaths(string path)
    {
        Assert.NotNull(HaloLayout.Error(new([new(20, [new(HaloPart.External, Path: path)])]), HaloScene.Day));
    }

    [Fact]
    public void GraphemeAndBytePagesStayWholeAndRightAlignedColumnStaysPut()
    {
        var player = new HaloLayoutPlayer();
        var row = new HaloRow([new(12, [new(HaloPart.Title)]), new(20, [new(HaloPart.Artist, Align: 2)])]);
        string title = string.Concat(Enumerable.Repeat("你a\u0301很棒", 6));
        var full = new StringBuilder();
        for (int i = 0; full.Length < title.Length && i < 32; i++)
        {
            string value = player.Render(row, i * 4000, double.PositiveInfinity, item => item.Part == HaloPart.Title ? title : "小舟");
            Assert.True(Protocol.FitsSinglePacket(value));
            Assert.Equal(32, Protocol.DisplayWidth(value));
            Assert.EndsWith("小舟", value);
            full.Append(value[..^2].TrimEnd());
            Assert.Contains(full.Length, StringInfo.ParseCombiningCharacters(title + "。"));
        }
        Assert.Equal(title, full.ToString());
    }

    [Theory]
    [InlineData((int)HaloPart.Network, "下 128.5M 上12.4M/s", "下 128.5M/s", "上 12.4M/s")]
    [InlineData((int)HaloPart.Disk, "读 256.2M 写28.5M/s", "读 256.2M/s", "写 28.5M/s")]
    public void NarrowMeterKeepsBothDirectionsAndUnits(int part, string value, string first, string second)
    {
        var player = new HaloLayoutPlayer();
        var row = new HaloRow([new(12, [new((HaloPart)part)])]);
        Assert.Equal(first, player.Render(row, 0, 9000, _ => value));
        Assert.Equal(second, player.Render(row, 4000, 5000, _ => value));
    }

    [Fact]
    public void TooNarrowNumericReadingsNeverBecomeAFalseValue()
    {
        var player = new HaloLayoutPlayer();
        Assert.NotNull(HaloLayout.Error(new([new(6, [new(HaloPart.Cpu)])]), HaloScene.Day));
        Assert.Null(HaloLayout.Error(new([new(6, [new(HaloPart.Cpu, 1)])]), HaloScene.Day));
        Assert.Equal("", player.Render(new([new(5, [new(HaloPart.Network)])]), 0, 9000, _ => "下 128.5M/s"));
        Assert.Equal("", player.Render(new([new(6, [new(HaloPart.External)])]), 0, 9000, _ => "12.4 MB/s"));
        Assert.Equal("", player.Render(new([new(3, [new(HaloPart.External)])]), 0, 9000, _ => "100%"));
    }
}
