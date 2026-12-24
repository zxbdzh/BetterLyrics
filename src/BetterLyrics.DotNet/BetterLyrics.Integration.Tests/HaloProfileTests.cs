using System.Text.Json;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public sealed class HaloProfileTests
{
    [Fact]
    public void ReviewSeparatesPermissionsAndRestoredMetersWithoutExposingPersonalFields()
    {
        var original = HaloProfile.Default;
        Assert.Empty((original with { Desk = new(MeterPlan: new()) }).ChangesFrom(original));
        var queued = original with { Desk = new(Hardware: true, MeterPlan: new(Hidden: 1 << (int)HaloMeter.Gpu)) };
        var draft = original with { Desk = new(Battery: true, Place: new("PrivateCity", 30, 120),
            Label: "私密", Anniversary: new(2027, 3, 4)), Phrases = "私密短句" };
        var state = new HaloProfiles(original, draft) { Pending = queued, Enabled = true };
        var lines = draft.ChangesFrom(state.Comparison);
        Assert.Equal(7, lines.Length);
        Assert.Contains("电脑电量：关闭 → 开启", lines);
        Assert.Contains("硬件与性能：开启 → 关闭", lines);
        Assert.Contains("单项指标 · GPU 占用：关闭 → 开启", lines);
        Assert.DoesNotContain(lines, line => line.Contains("Private") || line.Contains("私密") || line.Contains("2027"));
        Assert.Empty(state.Discard().Draft.ChangesFrom(state.Comparison));
    }

    [Fact]
    public void ReviewUsesEachLegacyLayoutAsItsOwnBaselineAndIgnoresShiftedColumns()
    {
        var original = HaloProfile.Default;
        var row = HaloLayout.Default(HaloScene.Gap, original.ClockHome);
        var edited = original with { Layouts = new(Gap: new([row.Columns[0], new(4, [new(HaloPart.Gpu)]),
            row.Columns[1] with { Width = 20 }])) };
        Assert.Equal(new[] { "间奏与尾奏：第 2 列新增 GPU 占用（4 格）", "间奏与尾奏：第 3 列宽度：24 格 → 20 格" },
            edited.ChangesFrom(original));
        var restore = original.ChangesFrom(edited);
        Assert.Contains("间奏与尾奏：恢复原布局", restore);
        Assert.Contains("间奏与尾奏：移除第 2 列 GPU 占用（4 格）", restore);
        Assert.Contains("间奏与尾奏：第 2 列宽度：20 格 → 24 格", restore);
        var custom = original with { Layouts = new(Night: HaloLayout.Default(HaloScene.Night, original.ClockHome)) };
        Assert.Equal("夜间：启用自定义布局", Assert.Single(custom.ChangesFrom(original)));
    }

    [Fact]
    public void ReviewTracksRotationOrderDuplicatesAndRedactsExternalBindings()
    {
        var row = HaloLayout.Preset(3);
        var original = HaloProfile.Default with { Layouts = new(Gap: row) };
        var group = row.Columns[2];
        var edit = new HaloLayoutEdit(row, 2);
        var added = edit.Place(2, false, 4, HaloPart.Gpu);
        var draft = original with { Layouts = new(Gap: added.Row) };
        Assert.StartsWith("间奏与尾奏：第 3 列新增 GPU 占用", Assert.Single(draft.ChangesFrom(original)));
        var reordered = edit.Update(group with { Items = [group.Items[1], group.Items[0], group.Items[0]], Seconds = 6 });
        var next = original with { Layouts = new(Gap: reordered.Row) };
        var lines = next.ChangesFrom(original);
        Assert.Equal(3, lines.Length);
        Assert.Contains(lines, line => line.Contains("轮播顺序") && line.Contains("待处理数"));
        Assert.Contains(lines, line => line.Contains("新增 内存"));
        Assert.Contains(lines, line => line.Contains("4 秒") && line.Contains("6 秒"));
        var bound = HaloProfile.Default with { Layouts = new(Instrumental: new([new(16, [new(HaloPart.External, Path: @"C:\private.json")])])) };
        var replaced = bound with { Layouts = new(Instrumental: new([new(16, [new(HaloPart.External, Path: @"C:\other.json")])])) };
        Assert.Equal("纯音乐与暂无歌词：第 1 列 外部数据更换绑定文件", Assert.Single(replaced.ChangesFrom(bound)));
        Assert.DoesNotContain(".json", string.Join("\n", bound.ChangesFrom(HaloProfile.Default)));
    }

    [Theory]
    [InlineData(HaloWindowColor.Theme, "BetterLyrics 主题色")]
    [InlineData(HaloWindowColor.PlayedLyrics, "已唱歌词色")]
    [InlineData(HaloWindowColor.Spectrum, "频谱色")]
    public void WindowSourceSurvivesDraftAndReviewWithoutEnablingLights(HaloWindowColor source, string label)
    {
        var original = HaloProfile.Default;
        var draft = original with { Rhythm = new() { WindowColor = source } };
        var state = new HaloProfiles(original, draft);
        var json = JsonSerializer.Serialize(state, HaloProfileJson.Default.HaloProfiles);
        var loaded = JsonSerializer.Deserialize(json, HaloProfileJson.Default.HaloProfiles)!;
        Assert.True(loaded.Valid());
        Assert.False(loaded.Draft.MusicLight);
        Assert.Equal(source, loaded.Draft.ToSettings().Rhythm.WindowColor);
        Assert.Equal(HaloWindowColor.None, loaded.Confirmed.Rhythm.WindowColor);
        Assert.Contains(label, Assert.Single(loaded.Draft.ChangesFrom(loaded.Confirmed)));
        Assert.False((draft with { FollowCover = false }).Valid());
        Assert.False((draft with { Rhythm = new() { WindowColor = (HaloWindowColor)99 } }).Valid());
    }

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
            Assert.Throws<InvalidDataException>(() => store.Save(state with { Draft = draft with { Lyrics = new() { Mode = 4 } } }));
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
    public void Version5666DoesNotReplaceAnEditedSongOrEnableNewSources()
    {
        string path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            // 按旧包的字段建样本，防止迁移把 .6 误当成 .5 来重置歌词或重拍。
            static string Old(int mode, bool follow) => $$"""
                {"ScreenFollowPlayback":{{(follow ? "true" : "false")}},
                 "Lyrics":{"Mode":{{mode}},"Threshold":16,"IntervalMs":3000,"SpeedMs":180,"Alignment":2,"Sync":true,"CompensationMs":40},
                 "MusicLight":true,"Rhythm":{"BeatEnabled":true,"BeatDensity":2,"BeatStrength":0},
                 "ClockHome":{"Enabled":true,"DayStart":"08:00:00","NightStart":"22:00:00",
                              "Day":{"RotationSeconds":14,"Computer":true,"Order":"2134567"},"Night":{} },
                 "PauseReturnSeconds":9,"Phrases":"","Desk":{} }
                """;
            File.WriteAllText(path, $$"""
                {"Enabled":true,"Screen":2,"Confirmed":{{Old(1, false)}},"Pending":{{Old(2, true)}},"Draft":{{Old(3, false)}}}
                """);
            var state = Assert.IsType<HaloProfiles>(new HaloProfileStore(path).Load());
            Assert.Equal(HaloControl.Yielded, state.Screen);
            Assert.False(state.Confirmed.ScreenFollowPlayback);
            Assert.True(state.Pending!.ScreenFollowPlayback);
            Assert.False(state.Draft.ScreenFollowPlayback);
            Assert.Equal((1, 2, 3), (state.Confirmed.Lyrics.Mode, state.Pending.Lyrics.Mode, state.Draft.Lyrics.Mode));
            foreach (var profile in new[] { state.Confirmed, state.Pending, state.Draft })
            {
                Assert.Equal(new HaloLayouts(), profile.Layouts);
                Assert.False(profile.SharePhase);
                Assert.True(profile.Rhythm.BeatEnabled);
                Assert.Equal(2, profile.Rhythm.BeatDensity);
                Assert.Equal(0, profile.Rhythm.BeatStrength);
                Assert.Equal(9, profile.PauseReturnSeconds);
                Assert.Equal(14, profile.ClockHome.Day.RotationSeconds);
                Assert.StartsWith("2134567", profile.ClockHome.Day.Order);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Version5665KeepsThreeIndependentProfilesAndDoesNotOptInToBeats()
    {
        // .5 存档里没有屏幕跟随、歌词样式、试验重拍字段。不要用新版对象反序列化自己的输出代替这个样本。
        var path = Path.Combine(Path.GetTempPath(), $"halo-{Guid.NewGuid():N}.json");
        try
        {
            static string Legacy(int mode, int offset) => $$"""
                {"LyricMode":{{mode}},"SyncOffsetMs":{{offset}},"MusicLight":true,"Rhythm":{"Sensitivity":5},
                 "ClockHome":{"DayStart":"08:00:00","NightStart":"22:00:00","Day":{"RotationSeconds":13},"Night":{} },
                 "Phrases":"","Desk":{},"PauseReturnSeconds":7,"DuetAlignment":true,"FollowCover":true}
                """;
            File.WriteAllText(path, $$"""
                {"Enabled":true,"Confirmed":{{Legacy(1, 0)}},"Pending":{{Legacy(0, 120)}},"Draft":{{Legacy(2, 0)}},"Screen":2}
                """);
            var store = new HaloProfileStore(path);
            var state = Assert.IsType<HaloProfiles>(store.Load());
            Assert.Equal(1, state.Confirmed.LyricMode);
            Assert.True(state.Confirmed.MusicLight);
            Assert.Equal(5, state.Confirmed.Rhythm.Sensitivity);
            Assert.Equal(120, state.Pending!.SyncOffsetMs);
            Assert.Equal(2, state.Draft.LyricMode);
            Assert.Equal(HaloControl.Yielded, state.Screen);
            foreach (var profile in new[] { state.Confirmed, state.Pending, state.Draft })
            {
                Assert.True(profile.ScreenFollowPlayback);
                Assert.Equal(0, profile.Lyrics.Mode);
                Assert.False(profile.Rhythm.BeatEnabled);
                Assert.Equal(1, profile.Rhythm.BeatStrength);
                Assert.Equal(1, profile.Rhythm.BeatDensity);
                Assert.Equal(7, profile.PauseReturnSeconds);
                Assert.Equal(13, profile.ClockHome.Day.RotationSeconds);
            }
            var queued = state.Pending with { ScreenFollowPlayback = false, Lyrics = new() { Mode = 1, Threshold = 12 } };
            var later = state.Draft with { Lyrics = new() { Mode = 2, Alignment = 2, SpeedMs = 200 },
                Rhythm = new() { BeatEnabled = true, BeatStrength = 0, BeatDensity = 2 } };
            store.Save(state with { Pending = queued, Draft = later });
            var saved = Assert.IsType<HaloProfiles>(store.Load());
            Assert.Equal(queued, saved.Pending);
            Assert.Equal(later, saved.Draft);
            // 控件用差异行的字段名点亮修改标记，名称必须与设置页一致。
            var changes = saved.Draft.ChangesFrom(saved.Confirmed);
            Assert.Contains("试验重拍  关 → 开", changes);
            Assert.Contains("重拍强度  中 → 弱", changes);
            Assert.Contains("跟拍密度  标准 → 紧跟", changes);
            Assert.Equal(state.Confirmed, saved.Confirmed);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1, "灯塔", "塔亮", "起来")]
    [InlineData(2, "灯", "灯塔亮起", "灯塔亮起来")]
    [InlineData(3, "灯塔亮", "起来", "起来")]
    public void LyricEffectsSeekFreezeAndReplayOnTheSameTimeline(int mode, string first, string middle, string last)
    {
        var profile = HaloProfile.Default with { Lyrics = new() { Mode = mode, Threshold = 4, IntervalMs = 1800,
            SpeedMs = 500, CompensationMs = 0, Alignment = 2 } };
        using var sim = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [], HaloPreviewScene.Lyrics, 0, HaloRehearsal.Example);
        HaloScreenFrame At(int pos, long now) => sim.RenderAt(DateTime.UnixEpoch, now, pos);
        Assert.Equal(new HaloScreenFrame(first, Protocol.Layout.Right), At(0, 0));
        var frame = At(1900, 1900);
        Assert.Equal(middle, frame.Text);
        Assert.Equal(frame, At(1900, 30000));
        Assert.Equal(last, At(3550, 31000).Text);
        Assert.Equal(first, At(0, 32000).Text);
        Assert.Equal(frame, At(1900, 33000));
    }

    [Fact]
    public void SyllablesDriveScrollAndTypewriterButNotUntimedOrTranslatedText()
    {
        var sample = HaloRehearsal.Example;
        var style = new HaloLyricStyle { Mode = 2, SpeedMs = 500, CompensationMs = 100, Threshold = 4 };
        var settings = (HaloProfile.Default with { Lyrics = style }).ToSettings();
        using var sim = new HaloScreenSimulator(settings, settings.ClockHome, [], HaloPreviewScene.Lyrics, 0, sample);
        string At(int pos) => sim.RenderAt(DateTime.UnixEpoch, pos, pos).Text;
        Assert.Equal("灯", At(499));
        Assert.Equal("灯塔", At(500));
        Assert.Equal("当", At(8343));
        Assert.Equal("当潮", At(8344));
        Assert.Equal("我们还会记得那片海", At(13999));
        Assert.Equal("你", At(15000));
        settings.LyricMode = 1;
        Assert.Equal("A", At(8100));
        settings.LyricMode = 0;
        settings.TypewriterSync = false;
        Assert.Equal("当", At(8344));
        settings.Typewriter = false;
        settings.AutoScroll = true;
        Assert.Equal("当潮", At(8787));
        Assert.Equal("潮声", At(8788));
        Assert.Equal("片海", At(13999));
        Assert.Empty(sample.Data.LyricsLines[2].PrimaryChars);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void DelayedSyllablesCannotHideTheEndOfALine(int mode)
    {
        var profile = HaloProfile.Default with { Lyrics = new() { Mode = mode, Threshold = 4, CompensationMs = -200 } };
        var sample = HaloRehearsal.Example with { Data = new([
            new() { PrimaryText = "灯塔亮", StartMs = 0, IsPrimaryHasRealSyllableInfo = true,
                PrimarySyllables = [new() { Text = "灯塔", StartMs = 0, EndMs = 950 },
                    new() { Text = "亮", StartIndex = 2, StartMs = 950, EndMs = 1000 }] },
            new() { PrimaryText = "海", StartMs = 1000 }
        ]) };
        using var sim = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [], HaloPreviewScene.Lyrics, 0, sample);
        string At(int pos) => sim.RenderAt(DateTime.UnixEpoch, pos, pos).Text;
        Assert.Equal("灯塔", At(850));
        Assert.EndsWith("塔亮", At(899));
        Assert.Equal("海", At(1001));
        Assert.EndsWith("塔亮", At(900));
        Assert.Equal("海", At(1000));
    }

    [Fact]
    public void TypingUsesTheSamePageOnsetsBeforeAndAfterCharacterExpansion()
    {
        const string text = "一二三四五六七八九十一二三四五六七八九十";
        var sample = HaloRehearsal.Example with { Data = new([
            new() { PrimaryText = text, StartMs = 0, IsPrimaryHasRealSyllableInfo = true,
                PrimarySyllables = [new() { Text = text, StartMs = 0, EndMs = 2000 }] },
            new() { PrimaryText = "海", StartMs = 4000 }
        ]) };
        var profile = HaloProfile.Default with { Lyrics = new() { Mode = 2, CompensationMs = 0 } };
        string AtSecondPage()
        {
            using var sim = new HaloScreenSimulator(profile.ToSettings(), profile.ClockHome, [], HaloPreviewScene.Lyrics, 0, sample);
            return sim.RenderAt(DateTime.UnixEpoch, 1600, 1600).Text;
        }
        var lazy = AtSecondPage();
        var line = sample.Data.LyricsLines[0];
        Assert.Empty(line.PrimaryChars);
        line.RebuildPrimaryChars();
        Assert.Equal("七", AtSecondPage());
        Assert.Equal("七", lazy);
    }

    [Fact]
    public void LongGraphemeRunsStayWithinBothBudgetsAndReachTheLastWord()
    {
        const string glyph = "e\u0301";
        var line = string.Concat(Enumerable.Repeat(glyph, 44)) + "结尾";
        var alternate = HaloLyricPages.Alternate(line, null);
        Assert.True(alternate.Length > 2);
        Assert.Equal(line, string.Concat(alternate.Select(page => page.Text)));
        var scroll = HaloLyricPages.Scroll(line, Protocol.LineCells);
        Assert.EndsWith("结尾", scroll[^1].Text);
        foreach (var page in scroll.Concat(alternate))
        {
            Assert.True(Protocol.FitsSinglePacket(page.Text));
            Assert.True(Protocol.DisplayWidth(page.Text) <= Protocol.LineCells);
            Assert.DoesNotContain("\u0301", page.Text.Replace(glyph, ""));
        }
    }

    [Fact]
    public void FollowingOffSkipsHoldCountdownAndSongChangesButNotClockRotation()
    {
        var profile = HaloProfile.Default with { PauseReturnSeconds = 60 };
        var settings = profile.ToSettings();
        using var sim = new HaloScreenSimulator(settings, profile.ClockHome, [], HaloPreviewScene.Lyrics, 0, HaloRehearsal.Example);
        string At(int pos, int now) => sim.RenderAt(new DateTime(2025, 6, 18, 14, 36, 0), now, pos).Text;
        Assert.Equal("灯塔亮起来", At(1000, 1000));
        settings.ScreenFollowPlayback = false;
        var clock = At(1000, 1001);
        Assert.Contains("CPU 18%", clock);
        Assert.Equal(clock, At(31000, 9000));
        Assert.Contains("内存 62%", At(32000, 11001));
        settings.ScreenFollowPlayback = true;
        Assert.Equal("我还记得啊", At(18300, 11002));
        Assert.Equal("1", At(32000, 11003));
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
    public void TrialShowsDensityAndStrengthIndependentlyWithinTheCeiling()
    {
        var rhythm = new HaloRhythmSettings { BeatEnabled = true, Accent = new(255, 64, 128, 255) };
        int Level(int ms, int density, int strength = 1, int ceiling = 60, bool paused = false) =>
            HaloLightDemo.Trial(rhythm with { BeatDensity = density, BeatStrength = strength }, ceiling, ms, paused).B;
        int Count(int density) => new[] { 2000, 2420, 2770, 3190 }.Count(at => Level(at, density) > Level(at + 160, density));
        Assert.Equal((2, 3, 4), (Count(0), Count(1), Count(2)));
        Assert.True(Level(2000, 1, 0) < Level(2000, 1) && Level(2000, 1) < Level(2000, 1, 2));
        Assert.Equal(Level(2160, 0, 0), Level(2160, 2, 2));
        Assert.Equal(Level(2000, 2), Level(2144, 2));
        Assert.Equal(Level(2160, 2), Level(2145, 2));
        var off = rhythm with { BeatEnabled = false };
        Assert.Equal(HaloLightDemo.Trial(off, 60, 2000, false), HaloLightDemo.Trial(off, 60, 2160, false));
        Assert.InRange(Level(2000, 2, 2, 20), 1, 85);
        Assert.Equal(Level(4000, 2), Level(2000, 2, paused: true));
        Assert.Equal(Level(3190, 2), Level(11190, 2));
    }

    [Fact]
    public void LegacySyncOnItsOwnIsNotTheSameAsAnAbsentSetting()
    {
        static HaloProfile Upgrade(HaloPixelBarSettings old)
        {
            var settings = JsonSerializer.Deserialize<HaloPixelBarSettings>(JsonSerializer.Serialize(old))!;
            return HaloProfile.Migrate(settings, "", new());
        }
        Assert.Equal(0, Upgrade(new()).Lyrics.Mode);
        Assert.Equal(0, Upgrade(new() { TypewriterSync = false }).Lyrics.Mode);
        Assert.False(Upgrade(new() { Typewriter = true, TypewriterSync = false }).Lyrics.Sync);
        var synced = Upgrade(new() { TypewriterSync = true, Typewriter = false, LatencyCompMs = 135 }).ToSettings();
        Assert.True(synced.Typewriter && synced.TypewriterSync);
        Assert.Equal(135, synced.LatencyCompMs);
        Assert.Equal(1, Upgrade(new() { AutoScroll = true, TypewriterSync = true }).Lyrics.Mode);
    }

    [Fact]
    public void LegacyTypewriterRestoresOnlyItsOwnCompensationAndDoesNotAuthorizePlayback()
    {
        var old = new HaloPixelBarSettings { Enable = true, LyricMode = 2, DuetAlignment = false, Typewriter = true,
            LatencyCompMs = 120, ClockStyle = 2, SmoothMusicLight = false, Rhythm = new() { UseAccent = true, BeatEnabled = true } };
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
        Assert.True(settings.Typewriter && settings.TypewriterSync);
        Assert.False(settings.AutoScroll || settings.AlternateSplit || settings.Rhythm.BeatEnabled);
        Assert.Equal(120, settings.LatencyCompMs);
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
