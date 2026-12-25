using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using PixelBar.Sdk.Protocol;
using System.Collections.Concurrent;
using System.Text;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloPixelBarTests
{
    [Theory]
    [InlineData(false, true, true, false, -1)]
    [InlineData(false, false, false, false, -1)]
    [InlineData(true, false, true, false, 500)]
    [InlineData(true, true, false, false, 500)]
    [InlineData(true, true, true, false, 100)]
    [InlineData(true, false, false, true, 100)]
    public void OnlyLyricsAndPreviewNeedFastTicks(bool connected, bool following, bool playing, bool preview, int interval) =>
        Assert.Equal(interval, HaloSyncPolicy.RefreshInterval(connected, following, playing, preview));
    [Theory]
    [InlineData(0xFF140000u, true)]
    [InlineData(0xFF140001u, true)]
    [InlineData(0xFF14FFFFu, true)]
    [InlineData(0xFF130001u, false)]
    [InlineData(0x00010001u, false)]
    [InlineData(0xFFFF0001u, false)]
    public void MatchesOnlyHaloUsagePage(uint usage, bool expected)
    {
        Assert.Equal(expected, Protocol.MatchesDeviceUsagePage(usage));
    }

    [Fact]
    public void TextPacketPreservesTheDeviceWireFormat()
    {
        var packet = Protocol.BuildTextPacket("A");

        Assert.Equal(64, packet.Length);
        Assert.Equal(new byte[] { 0x2E, 0xAA, 0xEC, 0xE8, 0, 3, 0, 1, 0x41, 0xC3 }, packet[..10]);
        Assert.All(packet[10..], value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData("中", 18)]
    [InlineData("😀", 13)]
    public void PacketTruncationKeepsWholeUnicodeCharacters(string character, int expectedCount)
    {
        var text = string.Concat(Enumerable.Repeat(character, 40));

        var clipped = Protocol.ClipToByteBudget(text);
        var packet = Protocol.BuildTextPacket(text);

        Assert.Equal(string.Concat(Enumerable.Repeat(character, expectedCount)), clipped);
        Assert.Equal(clipped, DecodeText(packet));
        Assert.InRange(packet[7], 1, Protocol.TextByteBudget);
    }

    [Fact]
    public async Task ClockCancelsPendingLyrics()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings());

        engine.SendLyric("过期歌词", 0, 1000);
        engine.ShowClock();
        await Task.Delay(180);

        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
    }

    [Theory]
    [InlineData(1, "2EAAECEF000901F0B4C800010000FFFBFF")]
    [InlineData(11, "2EAAECEF000901F0B4C80001000AFF0500")]
    public void PatternReportEncoderMatchesPinnedUpstreamPackets(int style, string expectedHex)
    {
        var packet = PatternReportEncoder.Encode(style);
        Assert.Equal(64, packet.Length);
        Assert.Equal(Convert.FromHexString(expectedHex), packet[..17]);
        Assert.All(packet[17..], value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void ClockStyleUsesTheSelectedUpstreamPattern(int style)
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings { ClockStyle = style });

        engine.ShowClock();

        Assert.Equal(PatternReportEncoder.Encode(style), device.Packets.Single());
    }

    [Fact]
    public void ClockStyleOnlyWritesWhileOnClockAndDoesNotRepeatOrInterruptPreview()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);

        engine.ShowText("正在播放");
        var lyricPacketCount = device.Packets.Count;
        settings.ClockStyle = 4;
        engine.UpdateSettings(settings);
        Assert.False(engine.ApplyClockStyle());
        Assert.Equal(lyricPacketCount, device.Packets.Count);

        engine.ShowClock();
        Assert.Equal(PatternReportEncoder.Encode(4), device.Packets.Last());
        settings.ClockStyle = 5;
        engine.UpdateSettings(settings);
        Assert.True(engine.ApplyClockStyle());
        var clockPacketCount = device.Packets.Count;
        Assert.False(engine.ApplyClockStyle());
        Assert.Equal(clockPacketCount, device.Packets.Count);

        Assert.True(engine.PreviewSpectrum(1, 0));
        var previewPacket = device.Packets.Last();
        settings.ClockStyle = 8;
        engine.UpdateSettings(settings);
        Assert.False(engine.ApplyClockStyle());
        Assert.Same(previewPacket, device.Packets.Last());
        device.Screen = new(previewPacket[11], previewPacket[12], previewPacket[13]);
        Assert.True(engine.EndPreview());
        engine.ShowClock();
        Assert.Equal(PatternReportEncoder.Encode(8), device.Packets.Last());
    }

    [Fact]
    public void InvalidClockStyleFallsBackToTheLegacyClockPacket()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings { ClockStyle = 12 });

        engine.ShowClock();

        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Single());
    }

    [Fact]
    public async Task AlternationUsesSelectedAlignmentFromItsFirstFrame()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AlternateSplit = true, AutoScroll = false, ScrollThreshold = 4, TextAlignment = 2
        });

        engine.SendLyric("天地玄黄宇宙洪荒", 0, 10000);
        await device.WaitForTextAsync("天地玄黄");

        Assert.Equal(Protocol.BuildLayoutPacket(Protocol.Layout.Right), device.Packets.First());
    }

    [Fact]
    public async Task AlternationCanTypeTheFirstSegment()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AlternateSplit = true, AutoScroll = false, ScrollThreshold = 4,
            Typewriter = true, TypewriterSpeed = 30
        });

        engine.SendLyric("天地玄黄宇宙洪荒", 0, 10000);

        await device.WaitForTextAsync("天");
    }

    [Fact]
    public async Task SynchronizedTypingIsIndependentOfOrdinaryTyping()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            Typewriter = false, TypewriterSync = true, LatencyCompMs = 0
        });

        engine.SendLyric("ABC", 1150, 6000,
            [new("A", 1000, 100), new("B", 1100, 100), new("C", 5000, 100)]);

        await device.WaitForTextAsync("AB");
    }

    [Theory]
    [InlineData(true, 8000, 9400, false)]  // 比上一次上报靠前，只是普通校时
    [InlineData(true, 9400, 8000, true)]   // 明显后退，可信回拖
    [InlineData(true, 9400, 9200, false)]  // 后退小于死区，按抖动处理
    [InlineData(false, 9400, 8000, false)] // 暂停期间不作为回拖
    [InlineData(true, -1, 0, false)]       // 没有上一次上报可比
    public void RewindDetectionUsesOnlyObservableBackwardReports(
        bool isPlaying, double lastReportedMs, double positionMs, bool expected)
    {
        Assert.Equal(expected, HaloSyncPolicy.IsCredibleRewind(isPlaying, lastReportedMs, positionMs));
    }

    [Theory]
    [InlineData(250000, 4500, 251000, true)]  // 曲尾重播后第一次采样已到 4.5 秒
    [InlineData(125000, 4500, 251000, false)] // 从中段回拖，不结束单曲律动
    [InlineData(250000, 6000, 251000, false)]
    [InlineData(3900, 200, 4000, true)]
    [InlineData(3900, 1500, 4000, false)]
    [InlineData(250000, 0, 0, false)]
    public void OnlyEndToStartRewindsEndMusicLight(double lastMs, double positionMs, double durationMs, bool ended)
    {
        Assert.Equal(ended, HaloSyncPolicy.IsEndToStart(lastMs, positionMs, durationMs));
    }

    [Fact]
    public void OrdinaryCorrectionKeepsTheSelectedLaterLine()
    {
        // 与服务相同的选行方式：行首 0/8000/10000，上报 9400 会算出 8000 那一行。
        var lineStarts = new[] { 0, 8000, 10000 };
        var candidate = Array.FindLastIndex(lineStarts, startMs => startMs <= 9400);
        Assert.Equal(1, candidate);

        // 已经显示 10000ms 的新行（下标 2）：普通校时不能退回上一行。
        Assert.Equal(2, HaloSyncPolicy.ResolveLineIndex(candidate, 2, isRewind: false));
        // 可信回拖才允许恢复目标行。
        Assert.Equal(1, HaloSyncPolicy.ResolveLineIndex(candidate, 2, isRewind: true));
        // 向前推进的新行不受保护影响。
        Assert.Equal(2, HaloSyncPolicy.ResolveLineIndex(2, 1, isRewind: false));
    }

    [Theory]
    [InlineData(true, false, 10100, 9400, true)]  // 偏差 700，需要对齐时钟
    [InlineData(true, false, 9700, 9400, false)]  // 偏差 300，死区内忽略
    [InlineData(true, true, 9700, 9400, true)]    // 可信回拖必须重新对齐
    [InlineData(false, false, 9700, 9400, true)]  // 暂停时同步位置
    public void ClockCorrectionFollowsTheSameDeadZone(
        bool isPlaying, bool isRewind, double localMs, double positionMs, bool expected)
    {
        Assert.Equal(expected, HaloSyncPolicy.NeedsClockCorrection(isPlaying, isRewind, localMs, positionMs));
    }

    [Fact]
    public async Task SameLineClockCorrectionDoesNotReplayTyping()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            Typewriter = false, TypewriterSync = true, LatencyCompMs = 0
        });
        List<CharTiming> timings = [new("A", 1000, 100), new("B", 1100, 100), new("C", 5000, 100)];

        engine.SendLyric("ABC", 5100, 6000, timings, 1, 1000);
        await device.WaitForTextAsync("ABC");
        var mark = device.Packets.Count;

        // 上报位置比本地插值落后但仍向前推进：只对齐时钟，不能退回重打。
        engine.SendLyric("ABC", 1600, 6000, timings, 1, 1000);
        await Task.Delay(200);

        Assert.DoesNotContain(device.Packets.Skip(mark),
            packet => IsTextPacket(packet) && DecodeText(packet) != "ABC");
    }

    [Fact]
    public async Task RewindWithinSameLineRepositionsTyping()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            Typewriter = false, TypewriterSync = true, LatencyCompMs = 0
        });
        List<CharTiming> timings = [new("A", 1000, 100), new("B", 1100, 100), new("C", 5000, 100)];

        engine.SendLyric("ABC", 5100, 6000, timings, 1, 1000);
        await device.WaitForTextAsync("ABC");
        var mark = device.Packets.Count;

        // 明确回拖到 B 的位置：允许重新定位到正确的前缀。
        engine.SendLyric("ABC", 1150, 6000, timings, 1, 1000, rewind: true);
        await device.WaitForPacketAsync(IsTextPacket, mark);
        Assert.Equal("AB", DecodeText(device.Packets.Skip(mark).First(IsTextPacket)));
    }

    [Fact]
    public async Task DifferentLinesWithSameTextAreNotDeduplicated()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings());

        engine.SendLyric("再见", 0, 1000, null, 1, 100);
        await device.WaitForTextAsync("再见");
        var mark = device.Packets.Count;

        // 不同行恰好同文本，即使位置差小于 500ms 也要重新显示。
        engine.SendLyric("再见", 100, 1000, null, 1, 2000);
        await device.WaitForPacketAsync(IsTextPacket, mark);
        Assert.Equal("再见", DecodeText(device.Packets.Skip(mark).First(IsTextPacket)));
    }

    [Fact]
    public async Task LongLineStopsAtTailWithoutWrapping()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AutoScroll = true, AlternateSplit = false, ScrollThreshold = 100
        });
        var text = new string(Enumerable.Range(0x4E00, 40).Select(code => (char)code).ToArray());

        engine.SendLyric(text, 9900, 10000, null, 1, 0);
        var tail = text[22..];
        await device.WaitForTextAsync(tail);
        var mark = device.Packets.Count;

        // 到末尾保持最后一屏，不再回绕到开头重播。
        await Task.Delay(1500);

        Assert.DoesNotContain(device.Packets.Skip(mark), IsTextPacket);
    }

    [Theory]
    [InlineData(8600, "四五六七八九十甲乙丙丁戊己庚辛")]
    [InlineData(9000, "五六七八九十甲乙丙丁戊己庚辛壬")]
    public async Task LongLineWindowFollowsSyllableTiming(int positionMs, string expected)
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AutoScroll = true, AlternateSplit = false, ScrollThreshold = 30, LatencyCompMs = 0
        });
        var text = "一二三四五六七八九十甲乙丙丁戊己庚辛壬癸";
        var timings = text.Select((character, index) =>
            new CharTiming(character.ToString(), index * 500, 400)).ToList();

        // 按指定进度核对首帧，不等后台计时器走到下一字才误判通过。
        engine.SendLyric(text, positionMs, 10000, timings, playbackRate: 0);
        await device.WaitForPacketAsync(IsTextPacket);
        Assert.Equal(expected, DecodeText(device.Packets.First(IsTextPacket)));
    }

    [Fact]
    public async Task MixedWidthWindowKeepsTheSungCharacterVisible()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AutoScroll = true, AlternateSplit = false, ScrollThreshold = 30, LatencyCompMs = 0
        });
        var ascii = new string('a', 15);
        var chinese = new string(Enumerable.Range(0x4E00, 20).Select(code => (char)code).ToArray());
        var text = ascii + chinese;
        var timings = text.Select((character, index) =>
            new CharTiming(character.ToString(), index * 500, 400)).ToList();

        // 唱到第 28 个字符（下标 27）：窗口要从下标 11 开始，正在唱的字才留在屏幕内。
        engine.SendLyric(text, 27 * 500, text.Length * 500, timings, playbackRate: 0);
        var expected = new string('a', 4) + chinese[..13];
        await device.WaitForTextAsync(expected);

        // 每个实际发出的窗口都必须同时满足显示宽度和 55 字节包预算。
        foreach (var packet in device.Packets.Where(IsTextPacket))
        {
            var window = DecodeText(packet);
            Assert.InRange(Protocol.DisplayWidth(window), 1, 30);
            Assert.InRange(Encoding.UTF8.GetByteCount(window), 1, Protocol.TextByteBudget);
            Assert.Equal(Protocol.PacketLen, packet.Length);
        }
    }

    [Fact]
    public async Task LineResumesAtCorrectPrefixAfterClock()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            Typewriter = false, TypewriterSync = true, LatencyCompMs = 0
        });
        List<CharTiming> timings = [new("A", 1000, 100), new("B", 1100, 100), new("C", 5000, 100)];

        engine.SendLyric("ABC", 5100, 6000, timings, 1, 1000);
        await device.WaitForTextAsync("ABC");
        var mark = device.Packets.Count;

        // 暂停显示时钟后再播放：按当前进度恢复，而不是从第一个字重打。
        engine.ShowClock();
        engine.SendLyric("ABC", 5200, 6000, timings, 1, 1000);
        // 时钟包和布局包都不算恢复。检查第一条新文字，不能被暂停前的同名歌词满足。
        await device.WaitForPacketAsync(IsTextPacket, mark);
        Assert.Equal("ABC", DecodeText(device.Packets.Skip(mark).First(IsTextPacket)));
    }

    [Fact]
    public async Task LongSinglePacketTextScrollsWithPlaybackInsteadOfHardwareScrolling()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AutoScroll = true, AlternateSplit = false, ScrollThreshold = 4
        });

        engine.SendLyric("abcdef", 0, 300);
        await device.WaitForTextAsync("cdef");

        // 单包长文本也走按进度推进的软件窗口，不再切设备固件的无节奏滚动。
        Assert.DoesNotContain(device.Packets,
            packet => packet.SequenceEqual(Protocol.BuildLayoutPacket(Protocol.Layout.ScrollRight)));
    }
    [Fact]
    public async Task PlaybackLongLineUsesTimedStaticPages()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        var text = new string('花', 20);
        display.SetLyrics(new([new() { PrimaryText = text, SourceEndMs = 10000 }]));

        display.Update(0, 0, true, localTime: Daytime);
        await device.WaitForTextAsync(text[..16]);
        var mark = device.Packets.Count;
        display.Update(4000, 4000, true, localTime: Daytime);
        Assert.Equal(mark, device.Packets.Count);
        display.Update(8000, 8000, true, localTime: Daytime);
        await device.WaitForTextAsync(text[16..]);
    }

    [Fact]
    public async Task SyncOffsetMovesLyricTimingWithoutMovingPlaybackPosition()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { SyncOffsetMs = 1000 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "歌", DurationMs = 60000 });
        display.SetLyrics(new([new() { PrimaryText = "第一句", StartMs = 5000 }]));

        display.Update(1000, 0, true, localTime: Daytime);
        await device.WaitForTextAsync("3");
        settings.SyncOffsetMs = 0;
        display.Update(1000, 1, true, rewind: true, localTime: Daytime);
        await device.WaitForTextAsync("歌");
    }


    [Fact]
    public async Task OversizedUtf8TextUsesSoftwareScrolling()
    {
        using var device = new RecordingDevice();
        using var engine = new DisplayEngine(device, new HaloPixelBarSettings
        {
            AutoScroll = true, AlternateSplit = false, ScrollThreshold = 100
        });
        var text = new string('中', 40);

        engine.SendLyric(text, 0, 10000);

        await device.WaitForTextAsync(new string('中', 18));
    }

    [Fact]
    public void ClockUpgradeKeepsBuiltInStyleAndPersistsOnlyExplicitChoices()
    {
        var json = BetterLyrics.Core.Serialization.SourceGenerationContext.Default.HaloPixelBarSettings;
        var settings = System.Text.Json.JsonSerializer.Deserialize("{\"Enable\":true,\"ClockStyle\":11}", json)!;
        Assert.False(settings.ClockHome.Enabled);
        Assert.Equal(10, settings.PauseReturnSeconds);
        settings.PauseReturnSeconds = 0;
        Assert.False(settings.ClockHome.Night.CenterTimeOnly);
        Assert.Equal(5, settings.ClockHome.Day.RotationSeconds);
        settings.ClockHome = new()
        {
            Enabled = true, NightStart = TimeSpan.FromHours(21),
            Night = new() { CenterTimeOnly = true, RotationSeconds = 15 }
        };
        settings.SyncOffsetMs = 123;
        var saved = System.Text.Json.JsonSerializer.Serialize(settings, json);
        var restored = System.Text.Json.JsonSerializer.Deserialize(saved, json)!;
        Assert.Equal(11, restored.ClockStyle);
        Assert.Equal(0, restored.PauseReturnSeconds);
        Assert.Equal(123, restored.SyncOffsetMs);
        Assert.Equal(settings.ClockHome, restored.ClockHome);
        Assert.DoesNotContain("IsValid", saved);
    }

    [Fact]
    public void ClockPositionUpdatesEvenWithinTheSameMinuteAndDoesNotMoveWhenContentRotates()
    {
        var night = Daytime.Date.AddHours(23);
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Update(0, 0, false, localTime: night);
        Assert.Equal(Protocol.BuildLayoutPacket(Protocol.Layout.Left), device.Packets.First());
        var theme = new HaloClockTheme { CenterTimeOnly = true };
        settings.ClockHome = settings.ClockHome with { Night = theme };
        display.Update(0, 1, false, localTime: night);
        Assert.Equal(Protocol.BuildLayoutPacket(Protocol.Layout.Center), device.Packets.Last(p => p[3] == 0xef));
        Assert.Equal("23:00", DecodeText(device.Packets.Last()));
        var count = device.Packets.Count;
        display.Update(0, 2, false, localTime: night);
        Assert.Equal(count, device.Packets.Count);
        using var sim = new HaloScreenSimulator(settings, settings.ClockHome, [], HaloPreviewScene.Night, 0);
        Assert.Equal(108, sim.Render(night, 1).Left);
        var draft = settings.ClockHome with { Night = theme with { Computer = true, RotationSeconds = 12 } };
        using var rotating = new HaloScreenSimulator(settings, draft, [], HaloPreviewScene.Night, 0);
        var cpu = rotating.Render(night, 0);
        Assert.Equal(0, cpu.Left);
        Assert.Equal(cpu, rotating.Render(night, 11999));
        var memory = rotating.Render(night, 12000);
        Assert.Equal(("23:00  内存 62%", 0), (memory.Text, memory.Left));
        rotating.Home.Next(13000);
        Assert.Equal(cpu, rotating.Render(night, 24999));
        Assert.Equal(memory, rotating.Render(night, 25000));
        Assert.Equal(5, (theme with { RotationSeconds = 0 }).RotationSeconds);
        Assert.Equal(60, (theme with { RotationSeconds = 999 }).RotationSeconds);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public async Task PauseReturnsToTheSelectedClockAndResumeUsesTheCurrentLine(bool custom, int seconds)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings
        {
            ClockStyle = 2, ClockHome = new() { Enabled = custom }, PauseReturnSeconds = seconds
        };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "停在这里" }, new() { StartMs = 1000, PrimaryText = "从这里唱" }]));
        display.Update(100, 100, true);
        await device.WaitForTextAsync("停在这里");
        void Pause(long elapsed) => display.Update(200, 200 + elapsed, false, localTime: Daytime);
        Pause(0);
        if (seconds > 0)
        {
            Pause(seconds * 1000 - 1);
            Assert.Equal("停在这里", DecodeText(device.Packets.Last()));
            Pause(seconds * 1000);
        }
        if (custom) Assert.Equal("21:08  周五 12/20", DecodeText(device.Packets.Last()));
        else Assert.Equal(PatternReportEncoder.Encode(2), device.Packets.Last());
        display.Update(1500, 4000, true);
        await device.WaitForTextAsync("从这里唱");
    }

    [Fact]
    public async Task EditingTheDelayKeepsTheOriginalPauseTimeAndDoesNotFreezeTheReturnedClock()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true }, PauseReturnSeconds = 2 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "暂停中" }]));
        display.Update(100, 100, true);
        await device.WaitForTextAsync("暂停中");
        display.Update(200, 200, false, localTime: Daytime);
        settings.PauseReturnSeconds = 5;
        display.Update(200, 3200, false, localTime: Daytime);
        Assert.Equal("暂停中", DecodeText(device.Packets.Last()));
        settings.PauseReturnSeconds = 3;
        display.Update(200, 3300, false, localTime: Daytime);
        Assert.Equal("21:08  周五 12/20", DecodeText(device.Packets.Last()));
        settings.PauseReturnSeconds = int.MaxValue;
        Assert.Equal(60, settings.PauseReturnSeconds);
        display.Update(200, 3400, false, localTime: Daytime.AddMinutes(1));
        Assert.Equal("21:09  周五 12/20", DecodeText(device.Packets.Last()));
        settings.PauseReturnSeconds = -1;
        Assert.Equal(0, settings.PauseReturnSeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShutdownAndSubsequentDisposalRestoreOnlyTheOwnedScreenOnce(bool manualChange)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockStyle = 4, ClockHome = HaloClockSettings.Information };
        using var engine = new DisplayEngine(device, settings, takeover: true);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Update(0, 0, false, localTime: Daytime);
        Assert.True(device.Screen is { Mode: 2 });
        var count = device.Packets.Count;
        // 模拟最后一次轮询之后，用户在机身切到了频谱。
        if (manualChange) device.Screen = new(1, 8, 2);

        engine.Dispose();
        engine.Dispose();

        Assert.Equal(count + (manualChange ? 0 : 1), device.Packets.Count);
        if (!manualChange) Assert.Equal(PatternReportEncoder.Encode(4), device.Packets.Last());
    }

    [Fact]
    public async Task LockOverridesThePauseDelayAndUnlockDoesNotRestoreTheHeldLyric()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true }, PauseReturnSeconds = 60 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "留词" }]));
        display.Update(100, 100, true);
        await device.WaitForTextAsync("留词");
        display.Update(100, 200, false, localTime: Daytime);
        Assert.Equal("留词", DecodeText(device.Packets.Last()));
        display.Update(100, 300, false, locked: true);
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
        display.Update(100, 400, false, localTime: Daytime);
        Assert.Equal("21:08  周五 12/20", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public async Task EnablingHomeWhileSingingAndDisablingDuringPauseKeepsTheOriginalHold()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockStyle = 2 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "还在唱" }]));
        display.Update(100, 100, true, localTime: Daytime);
        await device.WaitForTextAsync("还在唱");
        var count = device.Packets.Count;

        settings.ClockHome = new() { Enabled = true };
        engine.UpdateSettings(settings);
        display.Update(500, 500, true, localTime: Daytime);
        display.Update(600, 600, false, localTime: Daytime);
        settings.ClockHome = settings.ClockHome with { Enabled = false };
        engine.UpdateSettings(settings);
        display.Update(600, 10599, false, localTime: Daytime);
        Assert.Equal(count, device.Packets.Count);
        display.Update(600, 10600, false, localTime: Daytime);
        Assert.Equal(PatternReportEncoder.Encode(2), device.Packets.Last());
    }

    [Fact]
    public void LockEndsSpectrumAndUnlockSkipsAheadInsteadOfReplayingThePreview()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航", DurationMs = 270000 });
        display.Update(2000, 2000, true, localTime: Daytime);
        Assert.True(display.PreviewSpectrum(2, 2100));
        display.Update(2200, 2200, true, locked: true);
        Assert.False(engine.IsPreviewing);
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
        var count = device.Packets.Count;
        display.Update(64000, 64000, true, locked: true);
        Assert.Equal(count, device.Packets.Count);
        display.Update(65000, 65000, true, localTime: Daytime.AddMinutes(1));
        Assert.Equal("夜航  01:05", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public void LockAndExitReplaceAPinnedPhraseWithTheSelectedBuiltInClock()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockStyle = 11, ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Home.SetPhrases(["第一条", "休息"]);
        display.Update(0, 0, false, localTime: Daytime);
        display.Run(HaloClockAction.Next, 100);
        display.Update(0, 100, false, localTime: Daytime);
        display.Run(HaloClockAction.Pin, 200);
        Assert.Equal("21:08  周五 12/20    休息", DecodeText(device.Packets.Last()));
        display.Update(0, 300, false, locked: true);
        Assert.Equal(PatternReportEncoder.Encode(11), device.Packets.Last());
        display.Update(0, 400, false, localTime: Daytime.AddMinutes(1));
        Assert.Equal("21:09  周五 12/20    休息", DecodeText(device.Packets.Last()));
        engine.Dispose();
        Assert.Equal(PatternReportEncoder.Encode(11), device.Packets.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HomeNeverTakesBackAnUnconfirmedScreenEvenOnExit(bool manual)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Update(0, 0, false, localTime: Daytime);
        Assert.Equal(new Protocol.ScreenState(2, 0, 0), device.Screen);
        var count = device.Packets.Count;
        device.Screen = manual ? new(2, 0, 1) : null;
        display.Update(0, 60000, false, localTime: Daytime.AddMinutes(1));
        Assert.True(engine.HasYielded);
        display.Home.Auto();
        display.Update(0, 60100, false, locked: true);
        engine.Dispose();
        Assert.Equal(count, device.Packets.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ScreenRecheckResumesTheCurrentLineWithoutReplayingMissedLyrics(bool badReply, bool seek)
    {
        using var device = new RecordingDevice { ConnectionId = new() };
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        long now = 0;
        using var engine = new DisplayEngine(device, settings) { ScreenTicks = () => now };
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Update(0, 0, false, localTime: Daytime);
        var clock = device.Screen;
        display.SetSong(new() { Title = "新歌", DurationMs = 30000 });
        display.Update(0, 0, true);
        var title = device.Screen;
        Assert.NotEqual(clock, title);
        var mark = device.Packets.Count;

        // 歌词比歌名晚到，第一次写歌词前只读到旧的左对齐布局，或收到损坏的回复。
        display.SetLyrics(new([
            new() { PrimaryText = "第一句" },
            new() { PrimaryText = "第二句", StartMs = 3000 },
            new() { PrimaryText = "第三句", StartMs = 6000 }
        ]));
        device.Screen = badReply ? null : clock;
        device.ScreenRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        display.Update(0, 0, true);
        await device.ScreenRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(engine.CheckScreen(force: true));
        Assert.False(engine.HasYielded);
        Assert.Equal(mark, device.Packets.Count);

        device.Screen = title;
        now = 200;
        display.Update(seek ? 3200 : 200, now, true);
        await device.WaitForPacketAsync(IsTextPacket, mark);
        Assert.Equal(seek ? "第二句" : "第一句", DecodeText(device.Packets.Skip(mark).First(IsTextPacket)));
        now = 300;
        display.Update(6200, now, true);
        await device.WaitForTextAsync("第三句");
        Assert.False(display.CanRun(HaloClockAction.Resume));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("unreadable")]
    [InlineData("reconnected")]
    [InlineData("expired")]
    public void ScreenRecheckNeverOverwritesAnUnconfirmedScreen(string outcome)
    {
        using var device = new RecordingDevice { ConnectionId = new() };
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        long now = 0;
        using var engine = new DisplayEngine(device, settings) { ScreenTicks = () => now };
        var display = new HaloPlaybackDisplay(engine, settings);
        engine.ShowText("歌名");
        var original = device.Screen;
        var mark = device.Packets.Count;
        device.Screen = null;
        Assert.False(engine.CheckScreen(force: true));
        Assert.False(engine.HasYielded);

        if (outcome == "reconnected") device.ConnectionId = new();
        device.Screen = outcome switch
        {
            "manual" => new(1, 8, 2),
            "unreadable" => null,
            _ => original
        };
        now = outcome == "expired" ? 1000 : 200;
        display.Update(0, now, false, localTime: Daytime);
        Assert.True(engine.HasYielded);
        device.Screen = original;
        now = 2000;
        display.Update(0, now, false, localTime: Daytime);
        engine.Dispose();
        Assert.Equal(mark, device.Packets.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScreenRecheckPreservesThePauseDeadlineAndRetriesTheClock(bool duringHold)
    {
        using var device = new RecordingDevice { ConnectionId = new() };
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true }, PauseReturnSeconds = 3 };
        long now = 0;
        using var engine = new DisplayEngine(device, settings) { ScreenTicks = () => now };
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "暂停中" }]));
        display.Update(0, now, true);
        await device.WaitForTextAsync("暂停中");
        var lyric = device.Screen;
        var mark = device.Packets.Count;
        void Pause(long at)
        {
            now = at;
            display.Update(0, now, false, localTime: Daytime);
        }
        Pause(100);
        // 留词时在例行查询中出错，或让例行查询通过，只在回钟写入前出错。
        if (!duringHold) Pause(2000);
        device.Screen = null;
        Pause(duringHold ? 2000 : 3100);
        Assert.Equal(mark, device.Packets.Count);
        device.Screen = lyric;
        Pause(now + 200);
        if (duringHold)
        {
            Assert.Equal(mark, device.Packets.Count);
            Pause(3100);
        }
        Assert.Equal("21:08  周五 12/20", DecodeText(Assert.Single(device.Packets.Skip(mark), IsTextPacket)));
        Assert.False(engine.HasYielded);
    }

    [Fact]
    public void ResumeRequiresReadableScreenAndPicksCurrentPlaybackInsteadOfOldCaption()
    {
        using var device = new RecordingDevice { Screen = new(1, 8, 1) };
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Update(0, 0, false, localTime: Daytime);
        Assert.True(engine.HasYielded);
        device.Screen = null;
        Assert.False(engine.ResumeControl());
        Assert.Empty(device.Packets);
        device.Screen = new(1, 8, 1);
        Assert.True(engine.ResumeControl());
        display.Reset();
        display.Update(93000, 5000, true, localTime: Daytime);
        Assert.Equal("21:08  01:33", DecodeText(device.Packets.Last()));
        device.Screen = new(1, 0, 3);
        Assert.False(engine.CheckScreen(force: true));
        Assert.True(engine.HasYielded);
    }

    [Fact]
    public void FixedPageSurvivesPlaybackButAutoDoesNotResumeAChangedScreen()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Home.SetPhrases(["第一条", "起身喝水"]);
        display.Update(0, 0, false, localTime: Daytime);
        display.Run(HaloClockAction.Next, 100);
        display.Update(0, 100, false, localTime: Daytime);
        display.Run(HaloClockAction.Pin, 200);
        Assert.Equal("21:08  周五 12/20    起身喝水", DecodeText(device.Packets.Last()));
        display.Update(7000, 8000, true, localTime: Daytime);
        Assert.False(display.CanRun(HaloClockAction.Next));
        display.Update(7000, 9000, false, localTime: Daytime);
        Assert.Equal("21:08  00:07", DecodeText(device.Packets.Last()));
        Assert.True(display.Home.Pinned);
        display.Update(7000, 19000, false, localTime: Daytime);
        Assert.Equal("21:08  周五 12/20    起身喝水", DecodeText(device.Packets.Last()));
        Assert.Single(device.Packets, p => p[3] == 0xef);
        device.Screen = new(1, 0, 1);
        Assert.False(engine.CheckScreen(force: true));
        display.Run(HaloClockAction.Auto, 19500);
        Assert.True(display.Home.Pinned);
        Assert.True(display.CanRun(HaloClockAction.Resume));
        display.Run(HaloClockAction.Resume, 19600);
        display.Run(HaloClockAction.Auto, 19700);
        display.Update(7000, 19700, false, localTime: Daytime.AddHours(1));
        Assert.Equal("22:08", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public void DisplayNeverOpensAnotherDeviceAndDropsPreviousSpectrumOnReconnect()
    {
        using var device = new RecordingDevice { IsConnected = false };
        using var engine = new DisplayEngine(device, new());
        engine.ShowText("旧歌词");
        engine.ShowClock();
        Assert.Empty(device.Packets);
        Assert.Equal(0, device.OpenCount);
        device.IsConnected = true;
        Assert.True(engine.PreviewSpectrum(1, 0));
        device.IsConnected = false;
        engine.BeforeReconnect();
        device.IsConnected = true;
        Assert.False(engine.IsPreviewing);
        Assert.True(engine.EndPreview());
        Assert.Single(device.Packets);
        engine.ShowText("新歌词");
        Assert.Equal("新歌词", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public void OfflineStartWaitsForConnectionAndLayoutFailureStopsAllWrites()
    {
        using var device = new RecordingDevice { IsConnected = false };
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Update(0, 0, false, localTime: Daytime);
        Assert.False(engine.HasYielded);
        device.IsConnected = true;
        device.FailWrite = true;
        display.Update(0, 200, false, localTime: Daytime);
        Assert.True(engine.HasYielded);
        device.FailWrite = false;
        display.Update(0, 900, false, locked: true);
        Assert.Empty(device.Packets);
    }
    private static readonly DateTime Daytime = new(2024, 12, 20, 21, 8, 0);

    [Fact]
    public void HomeAlternatesAndPinFreezesThePageButNotTheTime()
    {
        var settings = new HaloClockSettings();
        Assert.False(settings.Enabled);
        var home = new HaloClockHome { Computer = (18, 62) };
        home.SetPhrases(HaloClockHome.Lines("  喝水\r\n\n走动  "));
        string At(long now) => home.Render(settings.Day, Daytime, now);
        const string prefix = "21:08  周五 12/20    ";
        Assert.Equal(prefix + "CPU 18%", At(0));
        Assert.Equal(prefix + "CPU 18%", At(4999));
        Assert.Equal(prefix + "内存 62%", At(5000));
        Assert.Equal(prefix + "喝水", At(10000));
        home.Next(10100);
        Assert.Equal(prefix + "走动", At(10100));
        Assert.Equal(prefix + "CPU 18%", At(15100));
        home.Pin();
        home.Computer = (8, 36);
        var night = Daytime.Date.AddDays(1).AddHours(22);
        Assert.Equal("22:00  周六 12/21    CPU 8%", home.Render(settings.Night, night, 3600000));
        home.Auto();
        Assert.Equal("22:00", home.Render(settings.Night, night, 3600001));
        Assert.False(home.CanAdvance);
    }

    [Fact]
    public void HomeSkipsMissingStatusAndRejectsInvalidSchedulesOrWidePhrases()
    {
        var clock = new HaloClockSettings { DayStart = TimeSpan.FromHours(21), NightStart = TimeSpan.FromHours(7) };
        Assert.Equal(clock.Day, clock.At(clock.DayStart));
        Assert.Equal(clock.Day, clock.At(TimeSpan.Zero));
        Assert.Equal(clock.Night, clock.At(clock.NightStart));
        Assert.False((clock with { DayStart = clock.NightStart }).IsValid);
        Assert.False((clock with { DayStart = TimeSpan.FromHours(24) }).IsValid);
        Assert.True(HaloClockHome.Fits(new string('花', 12) + "!"));
        Assert.False(HaloClockHome.Fits(new string('花', 13)));
        Assert.False(HaloClockHome.Fits(new string('é', 25)));
        Assert.False(HaloClockHome.Fits("两\t行"));
        var home = new HaloClockHome();
        home.SetPhrases(["休息"]);
        Assert.Equal("21:08  周五 12/20    休息", home.Render(clock.Day, Daytime, 1000));
        Assert.False(home.CanAdvance);
        home.Computer = (100, 100);
        Assert.True(home.CanAdvance);
        Assert.Equal("21:08  周五 12/20    CPU 100%", home.Render(clock.Day, Daytime, 6000));
        home.Computer = null;
        Assert.Equal("21:08  周五 12/20    休息", home.Render(clock.Day, Daytime, 6001));
        home.SetPhrases([]);
        Assert.Equal("21:08  周五 12/20", home.Render(clock.Day, Daytime, 6002));
        Assert.False(home.CanAdvance);
        home.Computer = (0, 100);
        Assert.Equal("21:08  周五 12/20    CPU 0%", home.Render(clock.Day, Daytime, 6003));
    }

    [Fact]
    public void SimulatorMatchesPhotographedWidthsAndLeavesTheSavedClockOff()
    {
        var settings = new HaloPixelBarSettings();
        var draft = settings.ClockHome with { Enabled = true, Day = new(Date: true) };
        var local = new DateTime(2026, 12, 21, 22, 34, 0);
        using var night = new HaloScreenSimulator(settings, draft, [], HaloPreviewScene.Night, 0);
        using var day = new HaloScreenSimulator(settings, draft, [], HaloPreviewScene.Day, 0);

        var time = night.Render(local, 0);
        var date = day.Render(local.AddMinutes(-103), 0);
        Assert.Equal(("22:34", 0, 5), (time.Text, time.Left, time.Cells));
        Assert.Equal(("20:51  周一 12/21", 0, 17), (date.Text, date.Left, date.Cells));
        Assert.Equal("08:00  周一 12/21", day.Render(local, 1).Text);
        Assert.False(settings.Enable);
        Assert.False(settings.ClockHome.Enabled);
    }

    [Fact]
    public void SimulatorPagesAndHoldsTheDraftWithoutUsingTheLyricAlignmentOrScrollThreshold()
    {
        var clock = new HaloClockSettings { Enabled = true };
        var settings = new HaloPixelBarSettings { ClockHome = clock, TextAlignment = 2, ScrollThreshold = 4 };
        using var sim = new HaloScreenSimulator(settings, clock, ["起身喝一杯温水"], HaloPreviewScene.Day, 100);
        const string prefix = "21:08  周五 12/20    ";
        var first = sim.Render(Daytime, 100);
        Assert.Equal((prefix + "CPU 18%", 0, 28), (first.Text, first.Left, first.Cells));
        Assert.Equal(first, sim.Render(Daytime, 5099));
        Assert.Equal(prefix + "内存 62%", sim.Render(Daytime, 5100).Text);
        sim.Home.Pin();
        sim.Home.Next(5200);
        Assert.Equal(prefix + "起身喝一杯", sim.Render(Daytime, 15200).Text);
        sim.Home.Next(15300);
        Assert.Equal(prefix + "温水", sim.Render(Daytime, 15300).Text);
        sim.Home.Auto();
        Assert.Equal(first, sim.Render(Daytime, 15400));
    }

    [Fact]
    public void PreviewReminderDoesNotLeakIntoOtherSimulatedScenes()
    {
        var settings = new HaloPixelBarSettings();
        var clock = settings.ClockHome;
        using var reminder = new HaloScreenSimulator(settings, clock, [], HaloPreviewScene.Reminder, 0);
        using var progress = new HaloScreenSimulator(settings, clock, [], HaloPreviewScene.Progress, 0);
        Assert.Equal("21:08  待处理 2", reminder.Render(Daytime, 0).Text);
        Assert.Equal("21:08  02:15/04:30", progress.Render(Daytime, 999).Text);
        Assert.Equal("21:08  02:16/04:30", progress.Render(Daytime, 1000).Text);
        Assert.Equal("21:08  02:19/04:30", progress.Render(Daytime, 4999).Text);
        Assert.Equal("21:08  02:20/04:30", progress.Render(Daytime, 5000).Text);
    }

    [Fact]
    public void VirtualLightFollowsTheAlbumAndSynthesizedBeatTimelineInEitherDirection()
    {
        var demo = new HaloLightDemo(new(255, 255, 102, 51), CancellationToken.None);
        var first = demo.At(0);
        Assert.False(first.IsPulse);
        Assert.True(first.Color.R > first.Color.B);
        for (var beat = 0; beat < 8; beat++)
        {
            var onset = 250 + beat * 500;
            Assert.False(demo.At(onset).IsPulse);
            var pulse = demo.At(onset + 50);
            Assert.True(pulse.IsPulse);
            Assert.True(pulse.Brightness > first.Brightness);
            Assert.False(demo.At(onset + 200).IsPulse);
            Assert.Equal(pulse, demo.At(onset + 4050));
        }
        Assert.Equal(first, demo.At(0));
        var fallback = new HaloLightDemo(default, CancellationToken.None);
        Assert.True(fallback.At(0).Color.B > fallback.At(0).Color.R);
    }

    [Fact]
    public void SmoothDemoAndSavedPreferenceDoNotStartFollowingOrFlash()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<HaloPixelBarSettings>("{}")!;
        Assert.True(old.SmoothMusicLight);
        Assert.False(old.Enable);
        var demo = new HaloLightDemo(new(255, 255, 102, 51), CancellationToken.None, old.SmoothMusicLight);
        Assert.All(Enumerable.Range(0, 400).Select(i => demo.At(i * 10)), frame => Assert.False(frame.IsPulse));
        Assert.NotEqual(demo.At(0).Color, demo.At(500).Color);
        Assert.Equal(demo.At(500), demo.At(4500));
        old.SmoothMusicLight = false;
        var json = System.Text.Json.JsonSerializer.Serialize(old);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<HaloPixelBarSettings>(json)!.SmoothMusicLight);
    }

    [Fact]
    public void VirtualLightHonorsCancellationBeforePreparingDrums()
    {
        Assert.Throws<OperationCanceledException>(() => new HaloLightDemo(default, new CancellationToken(true)));
    }

    [Fact]
    public void SimulatorUsesRealCountdownAndLyricPacketsAndRestartsTheDemo()
    {
        var settings = new HaloPixelBarSettings { TextAlignment = 2 };
        using var sim = new HaloScreenSimulator(settings, settings.ClockHome, [], HaloPreviewScene.Lyrics, 0);
        var first = sim.Render(Daytime, 0);
        Assert.Equal(("3", 124), (first.Text, first.Left));
        Assert.Equal("2", sim.Render(Daytime, 1000).Text);
        Assert.Equal("1", sim.Render(Daytime, 2000).Text);
        var lyric = sim.Render(Daytime, 3000);
        Assert.Equal(("风把晚霞吹向海面", 128), (lyric.Text, lyric.Left));
        Assert.Equal(first, sim.Render(Daytime, HaloScreenSimulator.DemoDurationMs));
    }


    [Fact]
    public void OfflinePauseHoldsLyricsThenShowsDraftWithoutEnablingTheDevice()
    {
        var source = new HaloPixelBarSettings { PauseReturnSeconds = 10 };
        var draft = new HaloClockSettings { Day = new() { CenterTimeOnly = true } };
        using var sim = new HaloScreenSimulator(source, draft, [], HaloPreviewScene.Lyrics, 0);
        var first = new HaloScreenFrame("风把晚霞吹向海面", Protocol.Layout.Center);
        Assert.Equal(first, sim.Render(Daytime, 4000));
        sim.TogglePause(4100);
        Assert.Equal(first, sim.Render(Daytime, 4100));
        Assert.True(sim.IsPaused);
        sim.Seek(8000, 6100);
        Assert.Equal(first, sim.Render(Daytime, 6100));
        Assert.Equal(8, sim.HoldSecondsLeft);
        source.PauseReturnSeconds = 2;
        Assert.Equal(new HaloScreenFrame("21:08", Protocol.Layout.Center), sim.Render(Daytime, 6100));
        Assert.True(sim.ShowingHome);
        source.PauseReturnSeconds = 60;
        Assert.Equal("21:08", sim.Render(Daytime, 80000).Text);
        Assert.Equal(8000, sim.PositionMs);
        sim.TogglePause(80000);
        Assert.Equal(new HaloScreenFrame("灯塔在远方亮起", Protocol.Layout.Center), sim.Render(Daytime, 80000));
        Assert.False(sim.IsPaused);
        source.PauseReturnSeconds = 0;
        sim.TogglePause(80001);
        Assert.Equal("21:08", sim.Render(Daytime, 80001).Text);
        Assert.False(source.ClockHome.Enabled || source.Enable || draft.Enabled);
    }

    [Fact]
    public void DemoSeeksAcrossSingersAndInterludeAndRefreshesCurrentLyricMode()
    {
        var source = new HaloPixelBarSettings { TextAlignment = 1 };
        using var sim = new HaloScreenSimulator(source, source.ClockHome, [], HaloPreviewScene.Lyrics, 900);
        sim.Seek(14500, 1000);
        Assert.Equal(new HaloScreenFrame("等你靠岸", Protocol.Layout.Right), sim.Render(Daytime, 1000));
        source.LyricMode = 1;
        Assert.Equal(new HaloScreenFrame("Till you reach shore", Protocol.Layout.Right), sim.Render(Daytime, 1000));
        source.LyricMode = 2;
        Assert.Equal(new HaloScreenFrame("deng ni kao an", Protocol.Layout.Right), sim.Render(Daytime, 1000));
        source.DuetAlignment = false;
        Assert.Equal(new HaloScreenFrame("deng ni kao an", Protocol.Layout.Left), sim.Render(Daytime, 1000));
        source.DuetAlignment = true;
        source.LyricMode = 0;
        sim.Seek(17000, 1000);
        Assert.Equal("21:08  00:17/00:34", sim.Render(Daytime, 1000).Text);
        Assert.Equal("3", sim.Render(Daytime, 4000).Text);
        Assert.Equal(new HaloScreenFrame("一起回家", Protocol.Layout.Center), sim.Render(Daytime, 7000));
        sim.Seek(13500, 7100);
        Assert.Equal(new HaloScreenFrame("沿着星光出发", Protocol.Layout.Left), sim.Render(Daytime, 7100));
        sim.Seek(-1, 7500);
        Assert.Equal("3", sim.Render(Daytime, 7500).Text);
        source.ShowCountdown = false;
        Assert.Equal("夜航", sim.Render(Daytime, 7500).Text);
        sim.TogglePause(7500);
        Assert.Equal("夜航", sim.Render(Daytime, 7500).Text);
        Assert.Equal(10, sim.HoldSecondsLeft);
        Assert.EndsWith("CPU 18%", sim.Render(Daytime, 17500).Text);
        Assert.Equal(0, sim.HoldSecondsLeft);
    }

    [Fact]
    public void PausingACountdownReturnsToClockWithoutFreezingTheNumber()
    {
        var source = new HaloPixelBarSettings();
        using var sim = new HaloScreenSimulator(source, source.ClockHome, [], HaloPreviewScene.Lyrics, 7500);
        Assert.Equal("3", sim.Render(Daytime, 7500).Text);
        sim.TogglePause(7500);
        Assert.EndsWith("CPU 18%", sim.Render(Daytime, 7500).Text);
        Assert.Equal(0, sim.HoldSecondsLeft);
    }

    [Theory]
    [InlineData("天青色等烟雨而我在等你呀!")]
    [InlineData("1234567890🌿a很长的短句")]
    [InlineData("€€€€€€€€€€€€€€€€")]
    public void DatedClockPagesKeepTheWholePhraseWithinTheDeviceLimits(string phrase)
    {
        var home = new HaloClockHome();
        home.SetPhrases([phrase]);
        var theme = new HaloClockTheme(Date: true, Phrases: true);
        const string prefix = "21:08  周五 12/20    ";
        var combined = "";
        for (var page = 0; combined.Length < phrase.Length && page < 3; page++)
        {
            var frame = home.Render(theme, Daytime, page * 5000);
            Assert.StartsWith(prefix, frame);
            Assert.True(Protocol.DisplayWidth(frame) <= 32);
            Assert.True(Protocol.FitsSinglePacket(frame));
            combined += frame[prefix.Length..];
        }
        Assert.Equal(phrase, combined);
        Assert.Equal("21:08  " + phrase, home.Render(theme with { Date = false }, Daytime, 20000));
    }

    private sealed class HerdrTestFolder : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory();
        public void Dispose() => Root.Delete(true);
    }

    [Fact]
    public void HerdrDoesNotInstallOnUpgradeOrTouchAnExtraFile()
    {
        using var folder = new HerdrTestFolder();
        var home = folder.Root;
        var mods = home.CreateSubdirectory("mods");
        Assert.Empty(HaloHerdr.Upgrade(home.FullName));
        Assert.Empty(mods.EnumerateDirectories());
        Assert.True(HaloHerdr.Install(home.FullName));
        Assert.Empty(HaloHerdr.Upgrade(home.FullName));
        var extra = Path.Combine(Assert.Single(mods.EnumerateDirectories()).FullName, "personal.txt");
        File.WriteAllText(extra, "keep");
        Assert.Contains("保留", HaloHerdr.Upgrade(home.FullName));
        Assert.Equal("keep", File.ReadAllText(extra));
    }

    [Fact]
    public void HerdrInstallsOnlyInAnExistingHomeAndNeverReplacesUserFiles()
    {
        using var folder = new HerdrTestFolder();
        var temp = folder.Root;
        Assert.False(HaloHerdr.Install(temp.FullName));
        var mods = temp.CreateSubdirectory("mods");
        Assert.True(HaloHerdr.Install(temp.FullName));
        var mod = Assert.Single(mods.GetDirectories());
        Assert.Equal("betterlyrics-halo", mod.Name);
        Assert.Equal(["main.js", "mod.json", "waits.js"], mod.GetFiles().Select(f => f.Name).Order());
        var main = Path.Combine(mod.FullName, "main.js");
        Assert.Contains("betterlyrics-halo.json", File.ReadAllText(main));
        File.WriteAllText(main, "user changes");
        Assert.False(HaloHerdr.Install(temp.FullName));
        Assert.Contains("保留", HaloHerdr.Upgrade(temp.FullName));
        Assert.Equal("user changes", File.ReadAllText(main));
        Assert.Equal(["data", "mods"], temp.GetDirectories().Select(d => d.Name).Order());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":1,\"\\uD800\":5}")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":2,\"latest\":5")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":2,\"latest\":5,\"title\":\"private\"}")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":2,\"count\":1}")]
    [InlineData("{\"version\":2,\"at\":10,\"count\":2,\"latest\":5}")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":-1,\"latest\":5}")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":1,\"latest\":11}")]
    [InlineData("{\"version\":1,\"at\":10,\"count\":0,\"latest\":5}")]
    public void HerdrRejectsUntrustedData(string json)
    {
        using var folder = new HerdrTestFolder();
        var temp = folder.Root;
        var file = Path.Combine(temp.FullName, "snapshot");
        Assert.Null(HaloWaitSnapshot.Read(file));
        File.WriteAllText(file, json);
        Assert.Null(HaloWaitSnapshot.Read(file));
    }

    [Fact]
    public async Task HerdrFeedUpdatesOnlyLivePreviewAndClearsRescindedOrExpiredCounts()
    {
        using var folder = new HerdrTestFolder();
        var path = Path.Combine(folder.Root.FullName, "snapshot");
        using var feed = new HaloHerdrFeed(path);
        var settings = new HaloPixelBarSettings();
        using var live = new HaloScreenSimulator(settings, settings.ClockHome, [], HaloPreviewScene.Herdr, 0);
        using var sample = new HaloScreenSimulator(settings, settings.ClockHome, [], HaloPreviewScene.Reminder, 0);
        Assert.Equal("21:08", live.Render(Daytime, 0).Text);

        async Task<HaloWaitSnapshot?> ReadAsync(long now, int? count)
        {
            // 模拟服务计时器的重复调用。只等待本次后台读取完成。
            for (var i = 0; i < 200; i++)
            {
                var value = feed.Poll(now);
                if (value?.Count == count) return value;
                await Task.Delay(10);
            }
            throw new TimeoutException("本地提醒快照没有更新。");
        }

        File.WriteAllText(path, """{"version":1,"at":10000,"count":3,"latest":0}""");
        var snapshot = await ReadAsync(0, 3);
        live.UpdateHerdr(snapshot, 10000);
        sample.UpdateHerdr(snapshot, 10000);
        Assert.Equal("21:08  待处理 3", live.Render(Daytime, 100).Text);
        Assert.Equal("21:08  待处理 2", sample.Render(Daytime, 100).Text);
        Assert.False(settings.Enable);
        live.UpdateHerdr(snapshot, 18000);
        Assert.Equal("21:08", live.Render(Daytime, 200).Text);
        File.WriteAllText(path, """{"version":1,"at":19000,"count":1,"latest":18900}""");
        // 时间停在下一次轮询之前，依靠文件变更通知更新。
        live.UpdateHerdr(await ReadAsync(999, 1), 19000);
        Assert.Equal("21:08  待处理 1", live.Render(Daytime, 1000).Text);
        File.Delete(path);
        live.UpdateHerdr(await ReadAsync(2000, null), 20000);
        Assert.Equal("21:08", live.Render(Daytime, 2000).Text);
        Assert.Null(live.LiveCount);
    }

    [Fact]
    public void HerdrUsesCurrentCountForTheRemainingGapWithoutRestartingTheNotice()
    {
        var home = new HaloClockHome();
        string? Step(int ms, int count, long latest, int available)
        {
            long utc = 10000 + ms;
            home.UpdateWaiting(new(utc, count, latest), utc, ms, true);
            return home.Notice(Daytime, ms, true, available);
        }

        Assert.Null(Step(0, 0, 0, 5000));
        Assert.Null(Step(100, 3, 10090, 1999));
        Assert.Equal("21:08  待处理 2", Step(200, 2, 10060, 3000));
        Assert.Equal("21:08  待处理 3", Step(1000, 3, 10950, 2200));
        Assert.Equal("21:08  待处理 3", Step(3199, 3, 10950, 1));
        Assert.Null(Step(3200, 3, 10950, 9000));
        Assert.Null(Step(3400, 0, 0, 9000));
        home.ResetWaiting();
        Assert.Null(Step(4000, 4, 13900, 5000));
    }

    [Fact]
    public void HerdrDoesNotRepeatOldWaitsOnHeartbeatReplacementOrReconnection()
    {
        using var folder = new HerdrTestFolder();
        var temp = folder.Root;
        var path = Path.Combine(temp.FullName, "snapshot");
        File.WriteAllText(path, """{"version":1,"at":10000,"count":2,"latest":9900}""");
        var current = Assert.IsType<HaloWaitSnapshot>(HaloWaitSnapshot.Read(path));
        Assert.False(current.Fresh(9999));
        Assert.False(current.Fresh(18000));
        var home = new HaloClockHome();
        string? Check(long utc, HaloWaitSnapshot? sample, bool enabled = true)
        {
            home.UpdateWaiting(sample, utc, utc - 9000, enabled);
            return home.Notice(Daytime, utc - 9000, enabled, 12000);
        }
        Assert.Null(Check(9500, null));
        Assert.Equal("21:08  待处理 2", Check(10000, current));
        Assert.Null(Check(15000, current with { At = 15000 }));
        Assert.Equal("21:08  待处理 2", Check(16000, current with { At = 16000, Latest = 15500 }));
        Assert.Equal("21:08  待处理 1", Check(16100, current with { At = 16100, Count = 1 }));
        Assert.Null(Check(16200, null));
        Assert.Null(Check(16300, current with { At = 16300, Latest = 15500 }));
        Assert.Null(Check(16400, current with { At = 16400, Latest = 16350 }, false));
        Assert.Null(Check(16500, current with { At = 16500, Latest = 16490 }));
        Assert.Null(Check(17000, current with { At = 17000, Latest = 0 }));
    }

    [Fact]
    public void HerdrIgnoresARequestFirstReadAfterTheSongChanged()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Home.UpdateWaiting(null, 10000, 0, true);
        display.SetSong(new() { Title = "下一首" });
        display.Home.UpdateWaiting(new(10900, 1, 10900), 11000, 1000, true);
        Assert.Null(display.Home.Notice(Daytime, 1000, true, 10000));
        display.Home.UpdateWaiting(new(11100, 2, 11100), 11200, 1200, true);
        Assert.Equal("21:08  待处理 2", display.Home.Notice(Daytime, 1200, true, 10000));
    }

    [Fact]
    public async Task HerdrUsesShortGapsAndYieldsToCountdownLockAndWithdrawal()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航" });
        display.SetLyrics(new([
            new() { PrimaryText = "出发", StartMs = 0, SourceEndMs = 3000 },
            new() { PrimaryText = "靠岸", StartMs = 12000 }
        ]));
        void Step(int ms, long latest, bool locked = false)
        {
            var utc = ms + 10000;
            display.Home.UpdateWaiting(new(utc, latest == 0 ? 0 : 1, latest), utc, ms, !locked);
            display.Update(ms, ms, true, localTime: Daytime, locked: locked);
        }
        Step(0, 8000);
        await device.WaitForTextAsync("出发");
        Step(2000, 11500);
        Assert.Equal("出发", DecodeText(device.Packets.Last()));
        Step(3000, 11500);
        Assert.Equal("21:08  待处理 1", DecodeText(device.Packets.Last()));
        Step(3300, 0);
        Assert.Equal("21:08  00:03", DecodeText(device.Packets.Last()));
        Step(3600, 13400);
        Assert.Equal("21:08  待处理 1", DecodeText(device.Packets.Last()));
        Step(3800, 13400, true);
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
        Step(4000, 13400);
        Assert.Equal("21:08  00:04", DecodeText(device.Packets.Last()));
        Step(4200, 14100);
        Assert.Equal("21:08  待处理 1", DecodeText(device.Packets.Last()));
        Step(9000, 14100);
        Assert.Equal("3", DecodeText(device.Packets.Last()));
        Step(12000, 14100);
        await device.WaitForTextAsync("靠岸");
        display.SetSong(new() { Title = "下一首" });
        Step(15000, 14100);
        Assert.Equal("下一首  00:15", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public void HomeOnlyShowsValidCountsOnceInAnAvailableGap()
    {
        var home = new HaloClockHome();
        home.SetPending(2, 20000);
        Assert.Null(home.Notice(Daytime, 100, true, 1999));
        Assert.Equal("21:08  待处理 2", home.Notice(Daytime, 1000, true, 5000));
        home.SetPending(2, 30000);
        Assert.Null(home.Notice(Daytime, 6000, true, 12000));
        home.SetPending(3, 30000);
        Assert.Null(home.Notice(Daytime, 7000, false, 6000));
        Assert.Null(home.Notice(Daytime, 8000, true, 6000));
        home.SetPending(1, 13000);
        Assert.Equal("21:08  待处理 1", home.Notice(Daytime, 8100, true, 10000));
        Assert.Null(home.Notice(Daytime, 13000, true, 10000));
    }

    [Fact]
    public void SameSongMetadataPatchUpdatesHeadingAndDurationWithoutRestartingProgress()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        var song = new SongInfo { Title = "夜航" };
        display.SetSong(song);
        void Play(int ms) => display.Update(ms, ms, true, localTime: Daytime);
        Play(0);
        song.Title = "夜航曲";
        song.Artist = "乐队";
        Play(500);
        Play(2000);
        song.DurationMs = 270000;
        Play(3500);
        Play(7000);
        Assert.Equal(["夜航", "夜航曲 - 乐队", "夜航曲  00:02", "夜航曲  00:03", "夜航曲  00:07"],
            device.Packets.Where(IsTextPacket).Select(DecodeText));
    }

    [Fact]
    public void LateTitleUpdatesProgressWithoutGoingBackToTheOpening()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        var song = new SongInfo { DurationMs = 270000 };
        display.SetSong(song);
        display.Update(0, 0, true, localTime: Daytime);
        song.Title = "夜航";
        display.Update(500, 500, true, localTime: Daytime);
        song.Artist = "乐队";
        display.Update(1000, 1000, true, localTime: Daytime);
        Assert.Equal(["21:08  00:00/04:30", "夜航  00:00", "夜航  00:01"],
            device.Packets.Where(IsTextPacket).Select(DecodeText));
    }

    [Fact]
    public void MarkedInstrumentalUsesMusicLayoutInsteadOfDesktopNotes()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "蓝天", DurationMs = 270000 });
        var lyrics = new LyricsData([new() { PrimaryText = "🎶🎶🎶" }]);
        display.SetLyrics(lyrics);
        Assert.Null(display.SamplingScene(Daytime, 0, true));
        lyrics.IsMarkedAsPureMusic = true;
        display.SetLyrics(lyrics);
        Assert.Equal(HaloScene.Instrumental, display.SamplingScene(Daytime, 0, true));
    }
    [Fact]
    public void LateMetadataDoesNotRestartTheCustomInstrumentalRowOrItsRotation()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        var song = new SongInfo { DurationMs = 270000 };
        display.SetSong(song);
        display.Board.Configure(HaloProfile.Default with { Layouts = new(Instrumental: new([
            new(8, [new(HaloPart.Elapsed)]), new(16, [new(HaloPart.Title), new(HaloPart.Artist)], 4)
        ])) });
        void Play(int ms) => display.Update(ms, ms, true, localTime: Daytime);
        Play(0);
        song.Title = "星港";
        Play(500);
        song.Artist = "乐队";
        Play(1000);
        Play(4000);
        Assert.Equal(["00:00", "00:00   星港", "00:01   星港", "00:04   乐队"],
            device.Packets.Where(IsTextPacket).Select(DecodeText));
    }

    [Fact]
    public void InstrumentalUsesFixedWidthHomeAndSeeksWithoutReplayingIntermediateFrames()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true }, ScrollThreshold = 8 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航", DurationMs = 270000 });
        void Play(int ms, bool seek = false) => display.Update(ms, ms, true, force: seek, localTime: Daytime);
        Play(0);
        Play(2000);
        Play(6999);
        Play(7000);
        Play(9000, true);
        display.Update(3000, 10000, true, rewind: true, localTime: Daytime);
        display.SetSong(new() { Title = "清晨" });
        Play(135000);
        Assert.Equal(["夜航", "夜航  00:02", "夜航  00:06", "夜航  00:07", "夜航  00:09",
            "夜航  00:03", "清晨  02:15"], device.Packets.Where(IsTextPacket).Select(DecodeText));
    }

    [Theory]
    [InlineData(8000, "21:08  待处理 1", "21:08  周五 12/20")]
    [InlineData(9001, "21:08  00:09", "21:08  周五 12/20    待处理 1")]
    public async Task HomeYieldsToCountdownAndLyricsAndOnlyHoldsActualLyrics(int at, string gap, string paused)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = new() { Enabled = true } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航" });
        display.SetLyrics(new([
            new() { PrimaryText = "出发", StartMs = 5500, SourceEndMs = 8000 },
            new() { PrimaryText = "靠岸", StartMs = 14000 }
        ]));
        foreach (var ms in new[] { 0, 2100, 2500, 5500 }) display.Update(ms, ms, true, localTime: Daytime);
        await device.WaitForTextAsync("出发");
        display.Home.SetPending(1, 50000);
        // 距离倒数只剩 1999 毫秒时，留到暂停回钟再提示。已在间奏提示的不能重播。
        display.Update(at, at, true, localTime: Daytime);
        display.Update(11000, 11000, true, localTime: Daytime);
        display.Update(14000, 14000, true, localTime: Daytime);
        await device.WaitForTextAsync("靠岸");
        display.Update(14500, 14500, false, localTime: Daytime);
        display.Update(14500, 24499, false, localTime: Daytime);
        Assert.Equal(["夜航", "3", "出发", gap, "3", "靠岸"], device.Packets.Where(IsTextPacket).Select(DecodeText));
        display.Update(14500, 24500, false, localTime: Daytime);
        Assert.Equal(paused, DecodeText(device.Packets.Last()));
        display.Update(14500, 24600, false, locked: true);
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
        display.Update(14500, 24700, false, localTime: Daytime);
        Assert.Equal("21:08  周五 12/20", DecodeText(device.Packets.Last()));
        var count = device.Packets.Count;
        display.Update(14500, 24800, false, localTime: Daytime.AddSeconds(1));
        Assert.Equal(count, device.Packets.Count);
    }

    [Fact]
    public async Task IntroAndBreakFollowPositionWithoutReplayingCountdown()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航", Artist = "乐队" });
        display.SetLyrics(new([
            new() { PrimaryText = "出发", StartMs = 8000, SourceEndMs = 10000 },
            new() { PrimaryText = "靠岸", StartMs = 16000 }
        ]));
        foreach (int pos in new[] { 0, 1999, 2000, 5000, 5200, 6000, 7000, 6800, 7999, 8000 })
            display.Update(pos, pos, true, localTime: Daytime);
        await device.WaitForTextAsync("出发");
        display.Update(10000, 10000, true, localTime: Daytime);
        display.Update(14100, 14100, true, localTime: Daytime);
        display.Update(16000, 16000, true, localTime: Daytime);
        await device.WaitForTextAsync("靠岸");
        display.Update(13000, 17000, true, rewind: true, localTime: Daytime);
        Assert.Equal(["夜航 - 乐队", "3", "2", "1", "出发", "21:08  00:10", "2", "靠岸", "3"],
            device.Packets.Where(IsTextPacket).Select(DecodeText));
    }

    [Theory]
    [InlineData(null, true, "长音")]
    [InlineData(4001, true, "长音")]
    [InlineData(4000, false, "21:08  00:09")]
    [InlineData(4000, true, "1")]
    public async Task NeverInferBreakFromEstimatedEndsOrShortGaps(int? sourceEnd, bool countdown, string expected)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ShowCountdown = countdown };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([
            new() { PrimaryText = "长音", EndMs = 2000, SourceEndMs = sourceEnd },
            new() { PrimaryText = "下一句", StartMs = 10000 }
        ]));
        display.Update(0, 0, true, localTime: Daytime);
        await device.WaitForTextAsync("长音");
        display.Update(9000, 9000, true, localTime: Daytime);
        Assert.Equal(expected, DecodeText(device.Packets.Last()));
    }

    [Fact]
    public async Task ExplicitBlankStartsBreakButOverlappingVocalsProtectLongNotes()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([
            new() { PrimaryText = "主唱", SourceEndMs = 8000 },
            new() { PrimaryText = "和声", StartMs = 1000, SourceEndMs = 3000 },
            new() { StartMs = 4000 },
            new() { PrimaryText = "下一句", StartMs = 10000 },
            new() { StartMs = 12000 },
            new() { PrimaryText = "再唱", StartMs = 21000 }
        ]));
        display.Update(7500, 1, true, localTime: Daytime);
        await device.WaitForTextAsync("和声");
        display.Update(13000, 2, true, localTime: Daytime);
        Assert.Equal("21:08  00:13", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public async Task DuetUsesSingerOrderAndCentersGroupsWithoutChangingUserAlignment()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { TextAlignment = 2, LyricMode = 1 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([
            new() { PrimaryText = "A", SecondaryText = "你", AgentId = "v2" },
            new() { PrimaryText = "我", AgentId = "v1", StartMs = 1000 },
            new() { PrimaryText = "合", AgentId = "v1000", StartMs = 2000 },
            new() { PrimaryText = "无", StartMs = 3000 }
        ]));
        foreach (var (time, text, layout) in new[] { (0, "你", Protocol.Layout.Left), (1000, "我", Protocol.Layout.Right),
            (2000, "合", Protocol.Layout.Center), (3000, "无", Protocol.Layout.Right) })
        {
            display.Update(time, time, true);
            await device.WaitForTextAsync(text);
            Assert.Equal(Protocol.BuildLayoutPacket(layout), device.Packets.Last(p => p[3] == 0xef));
        }
        Assert.Equal(2, settings.TextAlignment);
    }

    [Fact]
    public async Task PauseKeepsLyricForTenSecondsAndSongChangeClearsOldTimeline()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "旧歌" }, new() { PrimaryText = "续唱", StartMs = 1000 }]));
        display.Update(100, 2500, true);
        await device.WaitForTextAsync("旧歌");
        display.Update(100, 2600, false);
        settings.ClockStyle = 2;
        engine.UpdateSettings(settings);
        Assert.False(engine.ApplyClockStyle());
        display.Update(1600, 12599, false, force: true);
        Assert.Equal("旧歌", DecodeText(device.Packets.Last()));
        display.Update(1600, 12600, false);
        Assert.Equal(PatternReportEncoder.Encode(2), device.Packets.Last());
        display.Update(1600, 13000, true);
        await device.WaitForTextAsync("续唱");
        display.SetSong(new() { Title = "新歌" });
        display.SetLyrics(new() { IsPlaceholder = true, LyricsLines = [new() { PrimaryText = "加载中" }] });
        display.Update(1600, 14000, true);
        Assert.Equal("新歌", DecodeText(device.Packets.Last()));
    }
    [Fact]
    public void ScreenReadbackRequiresTheWholeValidatedReport()
    {
        var report = new byte[64];
        Convert.FromHexString("2FBBECEE000C0066CCFF00010803FF00FFFFDB").CopyTo(report, 0);
        Assert.Equal(new Protocol.ScreenState(1, 8, 3), Protocol.ParseScreen(report));
        Assert.Null(Protocol.ParseScreen(report.AsSpan(0, 18)));
        report[13] = 2;
        Assert.Null(Protocol.ParseScreen(report));
    }

    [Fact]
    public async Task ManualSpectrumExpiresIntoCurrentLineWithoutReplayingMissedLyrics()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([
            new() { PrimaryText = "开场" },
            new() { PrimaryText = "跳过", StartMs = 2000 },
            new() { PrimaryText = "当前", StartMs = 4000 }
        ]));
        display.Update(0, 100, true);
        await device.WaitForTextAsync("开场");
        Assert.True(display.PreviewSpectrum(4, 200));
        var spectrum = device.Packets.Last();
        Assert.Equal(64, spectrum.Length);
        Assert.Equal(new byte[] { 1, 8, 3 }, spectrum[11..14]);
        device.Screen = new(1, 8, 3);
        display.Update(2000, 2200, true);
        display.Update(4999, 5199, true);
        Assert.Same(spectrum, device.Packets.Last());
        display.Update(5000, 5200, true);
        await device.WaitForTextAsync("当前");
        Assert.Equal(["开场", "当前"], device.Packets.Where(IsTextPacket).Select(DecodeText));
        Assert.False(engine.IsPreviewing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreviewYieldsOnManualChangeOrNoReplyEvenDuringExit(bool manual)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        Assert.True(display.PreviewSpectrum(1, 0));
        device.Screen = manual ? new Protocol.ScreenState(1, 8, 2) : null;
        display.Update(5000, 5000, true);
        Assert.True(engine.HasYielded);
        display.SetSong(new() { Title = "另一首歌" });
        display.Update(0, 5100, true);
        engine.Dispose();
        Assert.Single(device.Packets);
    }

    [Fact]
    public void PreviewRejectsUnknownStateAndRestoresClockOnEarlyExit()
    {
        using var device = new RecordingDevice { Screen = null };
        using var engine = new DisplayEngine(device, new());
        Assert.False(engine.PreviewSpectrum(1, 0));
        device.Screen = new(2, 0, 1);
        Assert.False(engine.PreviewSpectrum(0, 0));
        Assert.Empty(device.Packets);
        Assert.True(engine.PreviewSpectrum(1, 0));
        device.Screen = new(1, 8, 0);
        engine.Dispose();
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
    }

    [Fact]
    public async Task WholeLineAppearsAtLineStartAndPauseKeepsItInsteadOfTheCountdown()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { TextAlignment = 1 };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        var line = new LyricsLine { PrimaryText = "唱", StartMs = 4000, IsPrimaryHasRealSyllableInfo = true };
        line.PrimaryChars.Add(new() { Text = "唱", StartMs = 12000 });
        display.SetLyrics(new([line]));
        display.Update(3500, 3500, true);
        await device.WaitForTextAsync("1");
        display.Update(4000, 4000, true);
        await device.WaitForTextAsync("唱");
        display.Update(4100, 4100, false);
        Assert.Equal("唱", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public void PreviewRejectsRepeatedStartAndKeepsTheFirstExpiry()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);

        Assert.True(display.PreviewSpectrum(1, 0));
        device.Screen = ScreenStateOfSpectrumPacket(device.Packets.Last());

        // 预览中再次开始必须被拒绝：不重发频谱包，也不把到期时间顺延到第二次请求之后。
        Assert.False(display.PreviewSpectrum(2, 1000));
        Assert.True(engine.IsPreviewing);
        Assert.Single(device.Packets);

        display.Update(0, 4999, true);
        Assert.True(engine.IsPreviewing);
        Assert.Single(device.Packets);

        // 仍是第一次开始起的 5 秒到期；设备仍显示这次下发的频谱，不算被接管。
        display.Update(0, 5000, true);
        Assert.False(engine.IsPreviewing);
        Assert.False(engine.HasYielded);
    }

    [Fact]
    public async Task EarlyEndResumesTheCurrentLineAndStillAllowsAnotherPreview()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([
            new() { PrimaryText = "开场" },
            new() { PrimaryText = "跳过", StartMs = 2000 },
            new() { PrimaryText = "当前", StartMs = 4000 }
        ]));
        display.Update(0, 100, true);
        await device.WaitForTextAsync("开场");

        Assert.True(display.PreviewSpectrum(1, 200));
        device.Screen = ScreenStateOfSpectrumPacket(device.Packets.Last());

        // 用户提前结束：未到 5 秒也立即结束，读回仍是这次下发的频谱就不算被接管。
        Assert.True(engine.EndPreview());
        Assert.False(engine.IsPreviewing);
        Assert.False(engine.HasYielded);

        // 结束后按当前进度重选行：不恢复预览前的文字，也不补放预览期间错过的行。
        display.Update(5000, 1000, true, force: true);
        await device.WaitForTextAsync("当前");
        Assert.Equal(["开场", "当前"], device.Packets.Where(IsTextPacket).Select(DecodeText));

        // 提前结束不同于被接管：设备回到歌词画面后可以再次预览。
        device.Screen = new(1, 0, 0);
        Assert.True(display.PreviewSpectrum(2, 1100));
    }

    [Fact]
    public async Task PauseAndSongChangeEndPreviewBeforeItsExpiry()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings();
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([new() { PrimaryText = "旧歌" }, new() { PrimaryText = "续唱", StartMs = 1000 }]));
        display.Update(100, 100, true);
        await device.WaitForTextAsync("旧歌");

        // 暂停：服务先强制结束预览，暂停期间回到时钟，不把频谱留在屏幕上。
        Assert.True(display.PreviewSpectrum(1, 200));
        device.Screen = ScreenStateOfSpectrumPacket(device.Packets.Last());
        Assert.True(engine.EndPreview());
        display.Update(100, 300, false, force: true);
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
        Assert.False(engine.IsPreviewing);

        // 换歌：同样先结束预览，新歌立刻显示，不等 5 秒到期。
        device.Screen = new(1, 0, 0);
        Assert.True(display.PreviewSpectrum(1, 500));
        device.Screen = ScreenStateOfSpectrumPacket(device.Packets.Last());
        Assert.True(engine.EndPreview());
        display.SetSong(new() { Title = "新歌" });
        display.Update(0, 600, true, force: true);
        await device.WaitForTextAsync("新歌");

        Assert.Equal(["旧歌", "新歌"], device.Packets.Where(IsTextPacket).Select(DecodeText));
    }

    // 设备读回的画面状态取自实际下发的频谱包，不写死样式字节。
    private static Protocol.ScreenState ScreenStateOfSpectrumPacket(byte[] spectrumPacket) =>
        new(spectrumPacket[11], spectrumPacket[12], spectrumPacket[13]);

    private static bool IsTextPacket(byte[] packet) => packet[3] == 0xE8;

    [Fact]
    public void ActiveTimerPausesTheVisibleGroupWithoutSkippingTheNextPage()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = HaloClockSettings.Information };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.Board.Configure(HaloProfile.Default with { Layouts = new(Day: new([
            new(16, [new(HaloPart.Time), new(HaloPart.Weekday), new(HaloPart.Date)], 5)
        ])) });
        string At(int ms, string? timer = null)
        {
            display.Home.Desk = display.Home.Desk with { Timer = timer };
            display.Update(0, ms, false, localTime: Daytime);
            return DecodeText(device.Packets.Last());
        }
        Assert.Equal("21:08", At(0));
        Assert.Contains("00:10", At(1000, "00:10"));
        Assert.Equal("21:08", At(11000));
        Assert.Equal("周五", At(15000));
    }

    [Fact]
    public void BoardWritesOneAlignedLineThroughLongAndShortGapsAndReturnsToLyrics()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ShowCountdown = true };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航", DurationMs = 40000 });
        display.SetLyrics(new([
            new() { PrimaryText = "出发", StartMs = 0, SourceEndMs = 6000 },
            new() { PrimaryText = "靠岸", StartMs = 18000, SourceEndMs = 21000 },
            new() { PrimaryText = "返航", StartMs = 27000, SourceEndMs = 31000 }
        ]));
        display.Board.Configure(HaloProfile.Default with { Layouts = new(Gap: new([
            new(16, [new(HaloPart.Progress)]),
            new(16, [new(HaloPart.Cpu), new(HaloPart.Memory), new(HaloPart.Waiting)], 4)
        ])) });
        display.Home.Computer = (18, 62);
        string At(int ms)
        {
            display.Home.UpdateWaiting(new(ms + 10000, 3, 9500), ms + 10000, ms, false);
            display.Update(ms, ms, true, localTime: Daytime);
            var packet = device.Packets.Last();
            Assert.True(IsTextPacket(packet));
            return DecodeText(packet);
        }
        Assert.Null(display.SamplingScene(Daytime, 0, true));
        Assert.Equal(HaloScene.Gap, display.SamplingScene(Daytime, 1000, true));
        Assert.Equal("出发", At(0));
        Assert.Equal("00:06 / 00:40   CPU 18%", At(6000));
        int writes = device.Packets.Count;
        Assert.Equal("00:06 / 00:40   CPU 18%", At(6500));
        Assert.Equal(writes, device.Packets.Count);
        Assert.Equal("00:10 / 00:40   内存 62%", At(10000));
        Assert.Equal("00:14 / 00:40   内存 62%", At(14000));
        Assert.Equal("3", At(15000));
        Assert.Equal("1", At(17999));
        Assert.Equal("靠岸", At(18000));
        Assert.Equal("00:21 / 00:40   待处理 3", At(21000));
        Assert.Equal("3", At(24000));
        Assert.Equal("返航", At(27000));
        Assert.Equal("00:31 / 00:40   CPU 18%", At(31000));
        Assert.StartsWith("00:39 / 00:40", At(39500));
    }

    [Theory]
    [InlineData(6000, 4001, false)]
    [InlineData(6000, 4000, true)]
    [InlineData(6000, 3000, true)]
    [InlineData(8000, 3000, true)]
    public void BoardBorrowsTheDesignatedColumnWhenTwoSecondsFitBeforeCountdown(int gap, int start, bool notify)
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ShowCountdown = true, ClockHome = new() { Enabled = false } };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetLyrics(new([
            new() { PrimaryText = "出发", StartMs = 0, SourceEndMs = 3000 },
            new() { PrimaryText = "靠岸", StartMs = 3000 + gap }
        ]));
        display.Board.Configure(HaloProfile.Default with { Layouts = new(Gap: new([
            new(9, [new(HaloPart.Elapsed)]), new(16, [new(HaloPart.Cpu), new(HaloPart.Memory)], 4, Alert: true)
        ])) });
        display.Home.Computer = (9, 62);
        display.Home.UpdateWaiting(new(10000, 3, 9500), 10000, 0, true);
        display.Home.UpdateWaiting(new(13000, 4, 12900), 13000, 3000, true);
        display.Update(start, start, true, localTime: Daytime);
        var before = $"00:0{start / 1000}    ";
        Assert.Equal(before + (notify ? "待处理 4" : "CPU 9%"), DecodeText(device.Packets.Last()));
        display.Update(start + 500, start + 500, true, localTime: Daytime);
        Assert.StartsWith(before, DecodeText(device.Packets.Last()));
        display.Update(gap, gap, true, localTime: Daytime);
        Assert.Equal("3", DecodeText(device.Packets.Last()));
        display.Update(gap + 3000, gap + 3000, true, localTime: Daytime);
        Assert.Equal("靠岸", DecodeText(device.Packets.Last()));
    }

    [Fact]
    public void BoardKeepsMissingColumnsAndHonorsLockAndFollowBeforeSendingAnythingPrivate()
    {
        using var device = new RecordingDevice();
        var settings = new HaloPixelBarSettings { ClockHome = HaloClockSettings.Information, ScreenFollowPlayback = false };
        using var engine = new DisplayEngine(device, settings);
        var display = new HaloPlaybackDisplay(engine, settings);
        display.SetSong(new() { Title = "夜航", Artist = "小舟", DurationMs = 60000 });
        display.Board.Configure(HaloProfile.Default with { Layouts = new(
            Day: new([new(12, [new(HaloPart.Waiting)]), new(8, [new(HaloPart.Time)])]),
            Night: new([new(8, [new(HaloPart.Weekday)])]),
            Instrumental: new([new(16, [new(HaloPart.Artist)])])) });
        display.Update(5000, 0, true, localTime: Daytime);
        Assert.Equal("            21:08", DecodeText(device.Packets.Last()));
        display.Home.UpdateWaiting(new(11000, 3, 9000), 11000, 1000, false);
        display.Update(6000, 1000, true, localTime: Daytime);
        Assert.Equal("待处理 3    21:08", DecodeText(device.Packets.Last()));
        display.Update(7000, 2000, true, localTime: Daytime, locked: true);
        Assert.Null(display.Board.Active);
        Assert.Equal(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock), device.Packets.Last());
        display.Update(8000, 3000, true, localTime: Daytime.AddHours(2));
        Assert.Equal("周五", DecodeText(device.Packets.Last()));
        settings.ScreenFollowPlayback = true;
        display.Update(9000, 4000, true, localTime: Daytime);
        Assert.Equal("小舟", DecodeText(device.Packets.Last()));
        display.SetLyrics(new([new() { PrimaryText = "已到岸", StartMs = 8000 }]));
        display.Update(10000, 5000, true, localTime: Daytime);
        Assert.Equal("已到岸", DecodeText(device.Packets.Last()));
    }

    private static string DecodeText(byte[] packet) =>
        Encoding.UTF8.GetString(packet, 8, packet[7]);

    private sealed class RecordingDevice : IHaloPixelBarDevice
    {
        private readonly SemaphoreSlim _packetSignal = new(0);
        public ConcurrentQueue<byte[]> Packets { get; } = new();
        public bool IsConnected { get; set; } = true;
        public bool FailWrite { get; set; }
        public Protocol.ScreenState? Screen { get; set; } = new(1, 0, 0);
        public object? ConnectionId { get; set; }
        public TaskCompletionSource? ScreenRead { get; set; }
        public Protocol.ScreenState? ReadScreen()
        {
            var screen = Screen;
            ScreenRead?.TrySetResult();
            return screen;
        }
        public byte[]? ReadAmbientLight(out object? connectionId)
        {
            connectionId = null;
            return null;
        }
        public bool? Write(byte[] packet, object connectionId, Func<bool> canWrite) => null;
        public int OpenCount { get; private set; }
        public bool Open() { OpenCount++; return true; }

        public bool Write(byte[] packet)
        {
            if (FailWrite) return false;
            if (packet[3] == 0xef)
                Screen = new(packet[11], packet[12], packet[13] == 0xff ? (byte)0 : packet[13]);
            Packets.Enqueue(packet);
            _packetSignal.Release();
            return true;
        }

        public Task WaitForTextAsync(string expected) =>
            WaitForPacketAsync(packet => packet[3] == 0xE8 && DecodeText(packet) == expected);

        public async Task WaitForPacketAsync(Func<byte[], bool> predicate, int skip = 0)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!Packets.Skip(skip).Any(predicate))
                await _packetSignal.WaitAsync(timeout.Token);
        }

        public void Dispose() => _packetSignal.Dispose();
    }
}
