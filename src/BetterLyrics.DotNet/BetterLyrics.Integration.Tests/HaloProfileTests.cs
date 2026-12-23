using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public sealed class HaloProfileTests
{
    [Fact]
    public void ReconnectAppliesOnlyTheQueuedVersionAndKeepsLaterDraftAndManualOverride()
    {
        var original = HaloProfile.Default;
        var queued = original with { LyricMode = 1, MusicLight = true, Phrases = "喝水", Desk = new(new("城市", 30, 120)) };
        var draft = queued with { DuetAlignment = false };
        var state = new HaloProfiles(original, draft)
        {
            Enabled = true, Target = HaloEndpoint.DeviceKey("speaker-1"), Pending = queued,
            Light = HaloControl.Yielded, Screen = HaloControl.Paused, ExpectedScreen = new(2, 0, 1)
        };
        var path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            var store = new HaloProfileStore(path);
            Assert.Null(store.Load());
            // 首次接管、写屏和退出会连续存盘；不能把尚未接管的灯光写成零字节快照。
            for (int i = 0; i < 4; i++)
            {
                store.Save(state with { Screen = HaloControl.Ready, Pending = null, Enabled = i != 0 });
                Assert.Null(Assert.IsType<HaloProfiles>(store.Load()).ExpectedLight);
            }
            store.Save(state);
            var saved = Assert.IsType<HaloProfiles>(store.Load());
            Assert.Equal(state, saved);
            Assert.Equal(queued, saved.Discard().Draft);
            Assert.Equal(queued, saved.Discard().Pending);
            Assert.Equal(3, draft.ChangesFrom((saved with { Pending = null }).Comparison).Count(c => c.Contains('→')));
            var online = Assert.IsType<HaloProfiles>(saved.Reconnect(state.Target));
            Assert.Null(online.Pending);
            Assert.Equal(queued, online.Confirmed);
            Assert.Equal(draft, online.Draft);
            Assert.Equal("左右对唱  开 → 关", Assert.Single(online.Draft.ChangesFrom(online.Comparison)));
            Assert.Equal(HaloControl.Yielded, online.Apply(state.Target).Light);
            Assert.Equal(HaloControl.Paused, online.Apply(state.Target).Screen);
            var stopped = saved.Stop();
            Assert.Null(stopped.Pending);
            Assert.False(stopped.Enabled);
            Assert.Equal(original, stopped.Confirmed);
            Assert.Equal(draft, stopped.Draft);
            Assert.Throws<InvalidDataException>(() => store.Save(state with { Draft = draft with { Brightness = 99 } }));
            Assert.Equal(saved, store.Load());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AgendaFollowsDraftAndQueueInMemoryButNeverSurvivesRestart()
    {
        var original = HaloProfile.Default;
        var meeting = new HaloMeeting(DateTime.Today, DateTime.Today.AddDays(1), "PrivateAgendaTitle", true);
        var imported = original with { Agenda = [meeting] };
        var edit = new HaloProfiles(original, imported) { Enabled = true, Target = HaloEndpoint.DeviceKey("speaker-1") };
        Assert.Empty(edit.Confirmed.Agenda);
        Assert.Empty(edit.Discard().Draft.Agenda);
        Assert.DoesNotContain(meeting.Label, Assert.Single(imported.ChangesFrom(original)));
        var queued = edit with { Pending = imported, Draft = original };
        Assert.Same(imported, queued.Discard().Draft);
        var online = Assert.IsType<HaloProfiles>(queued.Reconnect(queued.Target));
        Assert.Equal(meeting, Assert.Single(online.Confirmed.Agenda));
        Assert.Empty(online.Draft.Agenda);
        Assert.Empty(online.Apply(online.Target).Confirmed.Agenda);

        var path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            var store = new HaloProfileStore(path);
            store.Save(online with { Draft = imported, Pending = imported });
            Assert.DoesNotContain(meeting.Label, File.ReadAllText(path));
            var saved = Assert.IsType<HaloProfiles>(store.Load());
            Assert.Empty(saved.Draft.Agenda);
            Assert.Empty(saved.Confirmed.Agenda);
            Assert.Empty(Assert.IsType<HaloProfile>(saved.Pending).Agenda);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TimedPhrasesUseTheSecondOnsetEvenWithoutExpandedCharacters()
    {
        var profile = HaloProfile.Default;
        using var preview = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [],
            HaloPreviewScene.Lyrics, 0, HaloRehearsal.Example);
        string At(int ms) => preview.RenderAt(DateTime.UnixEpoch, ms, ms).Text;
        Assert.Equal("当潮声漫过这座小城", At(8000));
        Assert.Equal("当潮声漫过这座小城", At(11999));
        Assert.Equal("我们还会记得那片海", At(12000));
        Assert.Equal("我们还会记得那片海", At(14999));
        Assert.Equal("你还记得吗", At(15000));
        Assert.Equal("当潮声漫过这座小城", At(9000));
    }

    [Fact]
    public void InstrumentalSplitsTheLongTitleOnceAndKeepsTheElapsedTimeVisible()
    {
        var profile = HaloProfile.Default;
        using var preview = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [],
            HaloPreviewScene.Lyrics, 0, HaloRehearsal.LongTitle);
        string At(int ms) => preview.RenderAt(DateTime.UnixEpoch, ms, ms).Text;
        Assert.Equal("当潮声漫过这座小城", At(0));
        Assert.Equal("当潮声漫过这座小城", At(1999));
        Assert.Equal("我们还会记得那片海", At(2000));
        Assert.Equal("我们还会记得那片海", At(3999));
        var progress = At(4000);
        Assert.EndsWith("…  00:04", progress);
        Assert.True(Protocol.DisplayWidth(progress) <= Protocol.LineCells && Protocol.FitsSinglePacket(progress));
        Assert.Equal(progress[..^5] + "02:15", At(135000));
    }

    [Fact]
    public void FrozenTrialUsesOnlyTheRequestedProfileAndPosition()
    {
        var sample = HaloRehearsal.Example;
        Assert.Equal(15000, sample.Starts[2]);
        var original = HaloProfile.Default with { LyricMode = 1 };
        using var pending = new HaloScreenSimulator(original.ToSettings(), original.ClockHome, [], HaloPreviewScene.Lyrics, 0, sample);
        using var draft = new HaloScreenSimulator((original with { DuetAlignment = false }).ToSettings(), original.ClockHome, [], HaloPreviewScene.Lyrics, 0, sample);
        var start = pending.RenderAt(DateTime.UnixEpoch, 15000, sample.Starts[2]);
        Assert.Equal("Do you remember?", start.Text);
        Assert.Equal(Protocol.Layout.Left, start.Layout);
        var frame = pending.RenderAt(DateTime.UnixEpoch, 18000, 18000);
        var other = draft.RenderAt(DateTime.UnixEpoch, 18000, 18000);
        Assert.Equal("I still remember", frame.Text);
        Assert.Equal(frame.Text, other.Text);
        Assert.Equal(Protocol.Layout.Right, frame.Layout);
        Assert.Equal(Protocol.Layout.Center, other.Layout);
        Assert.Equal(frame, pending.RenderAt(DateTime.UnixEpoch, 18000, 18000));
        var rhythm = new HaloRhythmSettings();
        Assert.True(HaloLightDemo.Trial(rhythm, 60, 2000, false).B > HaloLightDemo.Trial(rhythm, 20, 2000, false).B);
        Assert.Equal(HaloLightDemo.Trial(rhythm, 60, 2000, true), HaloLightDemo.Trial(rhythm, 60, 4000, false));
    }

    [Fact]
    public void UpgradePreservesPreferencesButDoesNotAuthorizePlaybackOrOldCompensation()
    {
        var old = new HaloPixelBarSettings { Enable = true, LyricMode = 2, DuetAlignment = false, Typewriter = true,
            LatencyCompMs = 120, ClockStyle = 2, SmoothMusicLight = false, Rhythm = new() { UseAccent = true } };
        var profile = HaloProfile.Migrate(old, "提醒", new());
        Assert.False(new HaloProfiles(profile, profile).Enabled);
        Assert.False(profile.MusicLight);
        Assert.False(profile.FollowCover);
        Assert.False(profile.ClockHome.Enabled);
        Assert.True(HaloProfile.Default.ClockHome.Enabled);
        Assert.Equal(10, HaloProfile.Default.ClockHome.Day.RotationSeconds);
        var settings = profile.ToSettings();
        Assert.Equal(2, settings.LyricMode);
        Assert.Equal(2, settings.ClockStyle);
        Assert.False(settings.DuetAlignment);
        Assert.Equal(0, settings.SyncOffsetMs);
        Assert.False(settings.AutoScroll || settings.Typewriter);
        Assert.True(settings.SmoothMusicLight);
    }

    [Fact]
    public void UpgradeSplitsLegacyPairsInPlaceAndKeepsOtherSlotsAndPermissions()
    {
        var old = new HaloPixelBarSettings { ClockHome = new()
        {
            Enabled = true,
            Day = new(Computer: true) { Desk = true, Order = "6324157", RotationSeconds = 17 },
            Night = new() { Desk = true, Hidden = 4, RotationSeconds = 5 }
        } };
        var desk = new HaloDeskOptions(new("城", 30, 120), Battery: true, Hardware: true, TemperatureRange: true,
            MeterPlan: new("210345678", Hidden: 1), Template: 3, Pair: new(HaloDeskField.Gpu, HaloDeskField.Battery));
        var migrated = HaloProfile.Migrate(old, "", desk);
        var day = migrated.ClockHome.Day;
        Assert.Equal(17, day.RotationSeconds);
        Assert.Equal(5, migrated.ClockHome.Night.RotationSeconds);
        Assert.False(migrated.ClockHome.Night.Selected(9));
        Assert.True(day.Selected(9));
        Assert.False(day.Selected(11));
        Assert.False(migrated.Desk.Peripherals || migrated.Desk.Game);
        Assert.Null(migrated.Desk.Pair);
        Assert.Equal(0, migrated.Desk.Template);
        var home = new HaloClockHome { Computer = (16, 42), Desk = new(null, "晴", null, null, "电量 34%",
            Meters: [new(HaloMeter.Network, "下 2K 上1K/s"), new(HaloMeter.Disk, "读 2K 写1K/s"), new(HaloMeter.Gpu, "GPU 28%")]) };
        string[] Cycle(HaloClockTheme theme, int count)
        {
            home.Auto();
            return Enumerable.Range(0, count).Select(i => home.Render(theme, DateTime.UnixEpoch, i * 17000L)[7..]).ToArray();
        }
        Assert.Equal(new[] { "GPU 28%", "电量 34%", "晴", "内存 42%", "CPU 16%", "读 2K 写1K/s", "GPU 28%" }, Cycle(day, 7));
        var combined = HaloProfile.Migrate(old, "", desk with { Template = 1, Pair = null });
        Assert.Equal(new[] { "电量 34%", "晴", "CPU 16%", "内存 42%", "GPU 28%" }, Cycle(combined.ClockHome.Day, 5));
        var agenda = HaloProfile.Migrate(old, "", desk with { Template = 2, Pair = null });
        home.Desk = home.Desk with { Agenda = "15:00 日程" };
        Assert.Equal(new[] { "15:00 日程", "电量 34%" }, Cycle(agenda.ClockHome.Day, 2));
    }

    [Fact]
    public void DayAndNightChooseDifferentPagesAndOnlySampleAuthorizedReadings()
    {
        var day = new HaloClockTheme(Date: true) { Desk = true, Order = "B812345679ACDEFGHIJ", Hidden = 1 << 12 };
        var night = day with { Order = "D123456789ABCEFGHIJ", Hidden = 1 << 7 | 1 << 10 };
        var options = new HaloDeskOptions(Hardware: true);
        Assert.True(options.ForTheme(day).Allows(HaloMeter.Network));
        Assert.False(options.ForTheme(day).Allows(HaloMeter.Gpu));
        Assert.False(options.ForTheme(night).Allows(HaloMeter.Network));
        Assert.True(options.ForTheme(night).Allows(HaloMeter.Gpu));
        Assert.False(options.ForTheme(day).Allows(HaloMeter.Fps));
        Assert.False(options.ForTheme(day).Allows(HaloMeter.Battery));
        Assert.False(options.ForTheme(night with { Desk = false }).Hardware);
        var home = new HaloClockHome { Desk = new(null, null, null, null, null, Agenda: "15:00 日程",
            Meters: [new(HaloMeter.Gpu, "GPU 28%"), new(HaloMeter.Network, "下 1024M 上1024M/s")]) };
        Assert.EndsWith("下 1024M/s", home.Render(day, DateTime.UnixEpoch, 0, true));
        home.Next(1);
        Assert.EndsWith("上 1024M/s", home.Render(day, DateTime.UnixEpoch, 1, true));
        home.Next(2);
        Assert.EndsWith("15:00 日程", home.Render(day, DateTime.UnixEpoch, 2, true));
        home.Pin();
        Assert.EndsWith("GPU 28%", home.Render(night, DateTime.UnixEpoch, 3, false));
        Assert.False(home.CanAdvance);
        Assert.EndsWith("下 1024M/s", home.Render(day, DateTime.UnixEpoch, 4, true));
    }

    [Fact]
    public void OnlyAUniquePreviouslyBoundSpeakerCanResumeWithoutSelection()
    {
        var key = HaloEndpoint.DeviceKey("speaker-one");
        Assert.NotNull(key);
        Assert.Null(HaloEndpoint.DeviceKey("000000"));
        Assert.Null(HaloEndpoint.DeviceKey(null));
        var a = new HaloEndpoint("A", 0x2D99, 0xA106, 0xFF140001, 64, 64, key);
        var b = a with { Path = "B", Key = HaloEndpoint.DeviceKey("speaker-two") };
        var targets = new HaloTargets();
        Assert.Null(targets.Resolve([b], true, key));
        Assert.Equal("A", targets.Resolve([a, b], true, key));
        targets.Disconnected();
        Assert.Null(targets.Resolve([a with { Key = null }], true, null));
        Assert.True(targets.Choose("A"));
        Assert.Equal("A", targets.Resolve([a with { Key = null }], true, null));
        Assert.Null(targets.SelectedKey);
        Assert.True(targets.UserSelected);
        targets.Disconnected();
        Assert.Equal("B", targets.Resolve([a with { Path = "B" }], true, key));
        Assert.Equal(key, targets.SelectedKey);
    }

    [Fact]
    public void DuplicateRecoveryCannotAuthorizeAStaleBindingOrReplaceTheQueuedProfile()
    {
        var target = HaloEndpoint.DeviceKey("first-speaker")!;
        var other = HaloEndpoint.DeviceKey("second-speaker")!;
        var original = HaloProfile.Default;
        var queued = original with { LyricMode = 1 };
        var draft = queued with { DuetAlignment = false };
        var path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            var store = new HaloProfileStore(path);
            store.Save(new(original, draft) { Target = target, Pending = queued, Enabled = true, AmbiguousKeys = [other] });
            store.RecordDuplicates([target]);
            var restored = Assert.IsType<HaloProfiles>(new HaloProfileStore(path).Load());
            Assert.Null(restored.Reconnect(target));
            Assert.Contains(other, restored.AmbiguousKeys!);
            Assert.Equal(queued, restored.Reconnect(target, confirmedOriginal: true)?.Confirmed);
            Assert.Equal(draft, restored.Draft);
            // 残缺记录也不能放行旧绑定。
            File.WriteAllText(path + ".duplicates", target[..12]);
            Assert.Throws<InvalidDataException>(() => store.Load());
        }
        finally
        {
            File.Delete(path + ".duplicates");
            File.Delete(path);
        }
    }

    [Fact]
    public void DuplicateSerialStillRequiresConfirmationAfterRestartWithOnlyOneSpeaker()
    {
        var key = HaloEndpoint.DeviceKey("duplicate-serial");
        var a = new HaloEndpoint("A", 0x2D99, 0xA106, 0xFF140001, 64, 64, key);
        var b = a with { Path = "B" };
        var targets = new HaloTargets();
        Assert.Equal("A", targets.Resolve([a], true, key));
        targets.Observe([a, a, b with { Usage = 0 }]);
        Assert.Null(targets.AmbiguousKeys);
        targets.Observe([a, b]);
        Assert.Equal(key, targets.SelectedKey);
        Assert.Equal(new[] { "A" }, targets.Paths);
        Assert.Equal(new[] { key }, targets.AmbiguousKeys);
        Assert.Null(targets.Resolve([a, b], true, key));
        var original = HaloProfile.Default;
        var queued = original with { LyricMode = 1 };
        var state = new HaloProfiles(original, queued)
        {
            Enabled = true, Target = key, Pending = queued, AmbiguousKeys = targets.AmbiguousKeys
        };
        var next = new HaloTargets { AmbiguousKeys = state.AmbiguousKeys };
        Assert.Null(next.Resolve([b], true, key));
        Assert.True(next.Choose("B"));
        Assert.Equal("B", next.Resolve([b], true, key));
        Assert.Null(state.Reconnect(next.SelectedKey));
        Assert.Equal(queued, state.Reconnect(next.SelectedKey, confirmedOriginal: true)?.Confirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReturningToDefaultClockDoesNotAuthorizeADifferentClockOnRestart(bool confirmed)
    {
        using var device = new Screen { State = new(2, 0, 1) };
        using var engine = new DisplayEngine(device, new(), takeover: true);
        engine.RestoreOwnership(false, false, device.State);
        device.OnWrite = () => device.State = confirmed ? new(1, 0, 2) : null;
        engine.Dispose();
        Assert.Equal((byte)(confirmed ? 2 : 0xff), engine.Expected?.Style);
        Assert.Equal(!confirmed, engine.Uncertain);
        device.State = new(1, 0, 8);
        using var restarted = new DisplayEngine(device, new(), takeover: true);
        restarted.RestoreOwnership(false, engine.Uncertain, engine.Expected);
        if (!confirmed) Assert.False(restarted.RecheckScreen());
        restarted.ShowText("不可覆盖");
        Assert.True(restarted.HasYielded);
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public void ReadOnlyRecheckCannotOverrideAManualSwitchEvenWithBuiltInClock()
    {
        using var device = new Screen();
        using var engine = new DisplayEngine(device, new(), takeover: true);
        engine.RestoreOwnership(false, true, new(2, 0, 1));
        engine.ShowText("拦截");
        Assert.False(engine.RecheckScreen());
        Assert.True(engine.Uncertain);
        device.State = new(2, 0, 1);
        Assert.True(engine.RecheckScreen());
        Assert.Equal(0, device.Writes);
        engine.ShowText("继续");
        Assert.Equal(1, device.Writes);
        device.State = new(1, 8, 1);
        engine.ShowClock();
        Assert.True(engine.HasYielded);
        Assert.False(engine.Uncertain);
        engine.RestoreOwnership(true, false, engine.Expected);
        Assert.False(engine.RecheckScreen());
        engine.Dispose();
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public void SelectingAnotherSpeakerNeverTransfersTheQueueOrOwnership()
    {
        var original = HaloProfile.Default;
        var queued = original with { LyricMode = 1 };
        var later = queued with { DuetAlignment = false };
        var first = HaloEndpoint.DeviceKey("speaker-one");
        var other = HaloEndpoint.DeviceKey("speaker-two");
        var state = new HaloProfiles(original, later)
        {
            Enabled = true, Target = first, Pending = queued, Light = HaloControl.Yielded, ExpectedScreen = new(2, 0, 1)
        };
        Assert.Null(state.Reconnect(other));
        Assert.Null(state.Reconnect(other, confirmedOriginal: true));
        Assert.Null(state.Reconnect(null));
        Assert.Null((state with { Target = null }).Reconnect(null));
        var resumed = Assert.IsType<HaloProfiles>(state.Reconnect(null, confirmedOriginal: true));
        Assert.Equal(first, resumed.Apply(null).Target);
        Assert.Equal(queued, resumed.Confirmed);
        Assert.Equal(later, resumed.Draft);
        Assert.Equal(HaloControl.Yielded, resumed.Light);
        Assert.Null(state.Stop().Reconnect(first));
        var rebound = state.Stop().Apply(other);
        Assert.Equal(other, rebound.Target);
        Assert.Equal(later, rebound.Confirmed);
        Assert.Null(rebound.Pending);
        Assert.Null(rebound.ExpectedScreen);
        Assert.Equal(HaloControl.Ready, rebound.Light);
    }

    private sealed class Screen : IHaloPixelBarDevice
    {
        public Protocol.ScreenState? State;
        public int Writes;
        public Action? OnWrite;
        public bool IsConnected => true;
        public bool Open() => true;
        public Protocol.ScreenState? ReadScreen() => State;
        public bool Write(byte[] packet) { Writes++; OnWrite?.Invoke(); return true; }
        public bool? Write(byte[] packet, object id, Func<bool> canWrite) => throw new NotSupportedException();
        public byte[]? ReadAmbientLight(out object? id) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
