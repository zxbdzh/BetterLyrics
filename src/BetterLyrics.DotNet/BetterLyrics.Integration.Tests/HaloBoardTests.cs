using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public sealed class HaloBoardTests
{
    private static readonly DateTime Afternoon = new(2025, 6, 18, 14, 36, 0);

    [Theory]
    [InlineData(0, "14:36   周三  06/18")]
    [InlineData(4, "           14:36 周三")]
    public void ClockPresetsUseOnlyTheCalendar(int index, string expected)
    {
        var board = new HaloBoard(new() { Computer = (18, 62) });
        board.Configure(HaloProfile.Default with { Layouts = new(Day: HaloLayout.Preset(index)) });
        var sources = Assert.IsType<BetterLyrics.Core.Models.Settings.HaloClockTheme>(board.Sources(HaloScene.Day));
        Assert.False(sources.Computer || sources.Desk || board.ReadsHerdr(HaloScene.Day));
        Assert.Equal(expected, board.Render(HaloScene.Day, Afternoon, 0));
        Assert.Equal(expected, board.Render(HaloScene.Day, Afternoon, 15000));
    }

    [Fact]
    public void MusicPresetKeepsProgressAndCpuWhileOnlyTheRightColumnRotates()
    {
        var home = new HaloClockHome { Computer = (18, 62) };
        var board = new HaloBoard(home);
        board.Configure(HaloProfile.Default with { Layouts = new(Instrumental: HaloLayout.Preset(3)) });
        string At(int ms) => board.Render(HaloScene.Instrumental, Afternoon, ms,
            song: new() { DurationMs = 180000 }, position: 4000 + ms, offset: ms);

        home.UpdateWaiting(new(10000, 3, 9100), 10000, 0, false);
        Assert.Equal("00:04/03:00  CPU 18%  内存 62%", At(0));
        Assert.Equal(2, board.Target);
        Assert.EndsWith("内存 62%", At(3999));
        Assert.Equal("00:08/03:00  CPU 18%  待处理 3", At(4000));
        home.UpdateWaiting(new(15000, 0, 0), 15000, 5000, false);
        Assert.Equal("00:09/03:00  CPU 18%  内存 62%", At(5000));
        Assert.EndsWith("内存 62%", At(9000));
    }

    [Fact]
    public void MusicPresetCentersTheVisibleLineWithoutMovingCustomColumns()
    {
        var row = HaloLayout.Preset(3);
        var profile = HaloProfile.Default with { Layouts = new(Instrumental: row) };
        using var screen = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [],
            HaloPreviewScene.Lyrics, 0, HaloRehearsal.LongTitle);
        screen.Board.Configure(profile, sample: true);
        HaloScreenFrame At(int ms) => screen.RenderAt(Afternoon, ms, ms);

        var memory = At(4000);
        var waiting = At(8000);
        Assert.Equal("00:04/03:00  CPU 18%  内存 62%", memory.Text);
        Assert.Equal("00:08/03:00  CPU 18%  待处理 3", waiting.Text);
        Assert.Equal((8, 8), (memory.Left, waiting.Left));
        screen.Home.Computer = (100, 100);
        Assert.Equal(4, At(12000).Left);

        // 旧模板的进度靠左，文字相同时也必须切回原来的对齐方式。
        var original = new HaloLayoutEdit(row).Replace(new(HaloPart.Progress, Format: 1)).Row;
        screen.Board.Configure(profile with { Layouts = new(Instrumental: original) }, sample: true);
        Assert.Equal(0, At(12000).Left);
    }

    [Fact]
    public void CenteredProgressKeepsTheBorrowedReminderForFiveSeconds()
    {
        var profile = HaloProfile.Default with
        {
            ClockHome = new() { Day = new(Reminders: true) },
            Layouts = new(Gap: HaloLayout.Preset(3))
        };
        using var screen = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [],
            HaloPreviewScene.Lyrics, 0, HaloRehearsal.Breaks);
        screen.Board.Configure(profile);
        HaloScreenFrame At(int ms) => screen.RenderAt(Afternoon, ms, ms);

        var memory = At(13000);
        Assert.EndsWith("内存 62%", memory.Text);
        screen.Home.SetPending(3, 30000);
        var first = At(14000);
        Assert.Equal(Protocol.Layout.Center, first.Layout);
        Assert.Equal(memory.Left, first.Left);
        Assert.EndsWith("CPU 18%  待处理 3", first.Text);
        Assert.EndsWith("待处理 3", At(18999).Text);
        Assert.EndsWith("内存 62%", At(19000).Text);
    }

    [Fact]
    public void MusicPresetFitsPeakReadingsAndKeepsElapsedTimeForLongTracks()
    {
        var home = new HaloClockHome { Computer = (100, 100) };
        var board = new HaloBoard(home);
        board.Configure(HaloProfile.Default with { Layouts = new(Gap: HaloLayout.Preset(3)) });
        home.UpdateWaiting(new(10000, 9999, 9100), 10000, 0, false);
        string At(int ms) => board.Render(HaloScene.Gap, Afternoon, ms,
            song: new() { DurationMs = 7200000 }, position: 3661000 + ms, offset: ms);

        var memory = At(0);
        Assert.StartsWith("  1:01:01 ", memory);
        Assert.EndsWith(" CPU 100%  内存 100%", memory);
        var waiting = At(4000);
        Assert.StartsWith("  1:01:05 ", waiting);
        Assert.EndsWith(" CPU 100% 待处理 9999", waiting);
        Assert.Equal(Protocol.LineCells, Protocol.DisplayWidth(waiting));
        Assert.True(Protocol.FitsSinglePacket(waiting));
    }

    [Fact]
    public void DeveloperPresetLeavesPhaseEmptyUntilShared()
    {
        var board = new HaloBoard(new() { Computer = (18, 62) });
        var profile = HaloProfile.Default with { Layouts = new(Day: HaloLayout.Preset(2)) };
        board.Configure(profile, sample: true);
        Assert.False(board.Sources(HaloScene.Day)!.Computer);
        Assert.Equal("14:36   待处理 3", board.Render(HaloScene.Day, Afternoon, 0));
        board.Configure(profile with { SharePhase = true }, sample: true);
        Assert.Equal("14:36   待处理 3    执行中", board.Render(HaloScene.Day, Afternoon, 0));
    }

    [Fact]
    public void PermanentCountAndSharedPhaseDoNotEnableAlertsOrReplayOldWaits()
    {
        var home = new HaloClockHome();
        var board = new HaloBoard(home);
        var profile = HaloProfile.Default with { Layouts = new(Day: new([
            new(12, [new(HaloPart.Waiting, 1)]), new(12, [new(HaloPart.Phase)])
        ])) };
        board.Configure(profile);
        string At(int ms, HaloWaitSnapshot? sample, bool alerts = false)
        {
            home.UpdateWaiting(sample, 10000 + ms, ms, alerts);
            return board.Render(HaloScene.Day, Afternoon, ms, home.Notice(Afternoon, ms, alerts, 12000) == null ? null : home.WaitingText).TrimEnd();
        }
        Assert.Equal("待处理 3", At(0, new(10000, 3, 9100, 5)));
        Assert.Null(home.Notice(Afternoon, 0, true, 12000));
        board.Configure(profile with { SharePhase = true });
        Assert.Equal("待处理 0    执行中", At(100, new(10100, 0, 0, 3), true));
        Assert.Equal("待处理 4    等待中", At(200, new(10200, 4, 10150, 5), true));
        Assert.Null(home.Notice(Afternoon, 300, true, 12000));
        Assert.Equal("", At(8200, new(10200, 4, 10150, 5), true));
        Assert.Equal("待处理 4", At(8500, new(18500, 4, 10150), true));
        Assert.Null(home.Notice(Afternoon, 8500, true, 12000));
        Assert.Equal("", At(8600, null, true));
    }

    [Fact]
    public void GroupControlsOnlyAffectTheTargetAndResetAtNight()
    {
        var home = new HaloClockHome { Computer = (18, 62) };
        var board = new HaloBoard(home);
        var row = new HaloRow([
            new(12, [new(HaloPart.Time), new(HaloPart.Weekday)], 5),
            new(16, [new(HaloPart.Cpu), new(HaloPart.Memory)], 10, Primary: true)
        ]);
        board.Configure(HaloProfile.Default with { Layouts = new(Day: row) });
        board.StartFrame(true);
        string At(int ms) => board.Render(HaloScene.Day, Afternoon, ms).TrimEnd();
        Assert.Equal("14:36       CPU 18%", At(0));
        var before = board.MenuKey;
        Assert.Equal(1, board.Target);
        Assert.True(board.CanPin);
        board.Run(HaloClockAction.Pin);
        home.Computer = (100, 62);
        Assert.Equal("周三        CPU 100%", At(5000));
        Assert.True(board.Select(0));
        Assert.NotSame(before, board.MenuKey);
        board.Run(HaloClockAction.Next);
        Assert.Equal("14:36       CPU 100%", At(5100));
        home.Computer = null;
        Assert.Equal("14:36", At(5200));
        Assert.True(board.Select(1));
        Assert.True(board.Pinned);
        board.StartFrame(false);
        board.StartFrame(true);
        Assert.Equal("14:36", At(5300));
        Assert.False(board.Pinned);
    }

    [Fact]
    public void PinnedWaitingPageRefreshesWithoutTurningOrReplayingAnAlert()
    {
        var home = new HaloClockHome();
        var board = new HaloBoard(home);
        var row = new HaloRow([new(12, [new(HaloPart.Waiting, 1), new(HaloPart.Time)], 5)]);
        board.Configure(HaloProfile.Default with { Layouts = new(Day: row) });
        board.StartFrame(true);
        string At(int ms, int count, int latest)
        {
            home.UpdateWaiting(new(10000 + ms, count, latest), 10000 + ms, ms, true);
            return board.Render(HaloScene.Day, Afternoon, ms, home.Notice(Afternoon, ms, true, 5000));
        }
        Assert.Equal("待处理 1", At(0, 1, 0));
        board.Run(HaloClockAction.Pin);
        Assert.Equal("待处理 2", At(5100, 2, 15100));
        Assert.True(board.Pinned);
        Assert.Null(home.Notice(Afternoon, 5200, true, 5000));
        Assert.Equal("待处理 0", At(5300, 0, 0));
    }

    [Fact]
    public void OnlyTheControllerPageRejectsPinAndRestartsRotationOnManualAdvance()
    {
        var home = new HaloClockHome { Computer = (18, 62) };
        home.Desk = home.Desk with { Meters = [new(HaloMeter.Controller, "XInput1 充足")] };
        var board = new HaloBoard(home);
        board.Configure(HaloProfile.Default with { Layouts = new(Day: new([
            new(16, [new(HaloPart.Cpu), new(HaloPart.Controller)], 5)
        ])) });
        string At(int ms) => board.Render(HaloScene.Day, Afternoon, ms);

        Assert.Equal("CPU 18%", At(0));
        Assert.True(board.CanPin);
        board.Run(HaloClockAction.Pin);
        Assert.Equal("CPU 18%", At(5000));
        board.Run(HaloClockAction.Next);
        Assert.Equal("XInput1 充足", At(5100));
        Assert.False(board.Pinned);
        Assert.False(board.CanPin);
        board.Run(HaloClockAction.Pin);
        Assert.Equal("XInput1 充足", At(10099));
        Assert.Equal("CPU 18%", At(10100));
        Assert.True(board.CanPin);
    }

    [Fact]
    public void PinKeepsPeripheralIdentityWhenAnotherOneRemains()
    {
        var home = new HaloClockHome { Computer = (18, 62) };
        var board = new HaloBoard(home);
        board.Configure(HaloProfile.Default with { Layouts = new(Day: new([
            new(16, [new(HaloPart.PeripheralBattery), new(HaloPart.Cpu)], 5)
        ])) });
        string Read(params HaloReading[] meters)
        {
            home.Desk = home.Desk with { Meters = meters };
            return board.Render(HaloScene.Day, Afternoon, 0);
        }
        var other = new HaloReading(HaloMeter.Battery, "B 90%");
        Assert.Equal("A 20%", Read(new(HaloMeter.Battery, "A 20%"), other));
        board.Run(HaloClockAction.Pin);
        Assert.Equal("", Read(other));
        Assert.Equal("A 15%", Read(other, new(HaloMeter.Battery, "A 15%")));
    }

    [Fact]
    public void BoundFilesStayPrivateThroughSaveQueueDraftAndTemplateRoundTrip()
    {
        string path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            var store = new HaloProfileStore(path);
            var source = new HaloRow([new(20, [new(HaloPart.External, Path: @"C:\demo\build.json")])]);
            var template = HaloLayout.Export(source);
            Assert.DoesNotContain("build.json", template);
            var copy = Assert.IsType<HaloRow>(HaloLayout.Import(template));
            Assert.Null(copy.Columns.Single().Items.Single().Path);
            var queued = HaloProfile.Default with { SharePhase = true, Layouts = new(Day: source) };
            var draft = queued with { SharePhase = false, Layouts = new(Night: copy) };
            var key = HaloEndpoint.DeviceKey("speaker-layout");
            store.Save(new(HaloProfile.Default, draft) { Enabled = true, Target = key, Pending = queued, Screen = HaloControl.Yielded });
            var saved = Assert.IsType<HaloProfiles>(store.Load());
            Assert.Null(saved.Confirmed.Layouts.Day);
            Assert.False(saved.Confirmed.SharePhase);
            Assert.True(HaloLayout.Same(copy, saved.Draft.Layouts.Night));
            Assert.True(HaloLayout.Same(source, saved.Comparison.Layouts.Day));
            Assert.Empty(saved.Comparison.ChangesFrom(queued));
            var online = Assert.IsType<HaloProfiles>(saved.Reconnect(key));
            Assert.True(online.Confirmed.SharePhase);
            Assert.False(online.Draft.SharePhase);
            Assert.Equal(HaloControl.Yielded, online.Screen);
            Assert.True(HaloLayout.Same(source, online.Confirmed.Layouts.Day));
            Assert.DoesNotContain("build.json", string.Join(" ", online.Draft.ChangesFrom(online.Comparison)));
            Assert.Throws<InvalidDataException>(() => store.Save(saved with { Draft = draft with { Layouts = new(Day: new([])) } }));
            Assert.True(HaloLayout.Same(source, store.Load()!.Comparison.Layouts.Day));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(@"""text"":""构建 72%""", "构建 72%")]
    [InlineData(@"""value"":72.5", "72.5")]
    [InlineData(@"""text"":""A\nB""", null)]
    [InlineData(@"""text"":""A\u202EB""", null)]
    [InlineData(@"""value"":""72.5""", null)]
    [InlineData(@"""text"":""构建"",""value"":72", null)]
    [InlineData(@"""text"":""构建"",""cmd"":""run""", null)]
    [InlineData(@"""text"":""构建"",""text"":""下载""", null)]
    public void DataFileIsStrictlyTypedBoundedAndTimeLimited(string fields, string? expected)
    {
        string path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, $$"""{"version":1,"at":10000,"ttl":5,{{fields}} }""");
            var result = HaloBoardFeed.Read(path);
            Assert.Equal(expected, result?.Text);
            if (result != null)
            {
                Assert.Null(result.ValueAt(9999));
                Assert.Equal(expected, result.ValueAt(14999));
                Assert.Null(result.ValueAt(15000));
            }
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(301, 0)]
    [InlineData(1, 4096)]
    public void InvalidLifetimeAndOversizedFileAreUnavailable(int seconds, int padding)
    {
        string path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, $$"""{"version":1,"at":10000,"ttl":{{seconds}},"value":17}""" + new string(' ', padding));
            Assert.Null(HaloBoardFeed.Read(path));
        }
        finally { File.Delete(path); }
    }
}
