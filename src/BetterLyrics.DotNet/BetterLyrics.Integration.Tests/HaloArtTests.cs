using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using NAudio.Wave;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloArtTests
{
    [Fact]
    public void PngCentersAndKeepsTransparentPixelsDarkAfterInverting()
    {
        using var image = new Image<Rgba32>(32, 32);
        image[0, 0] = new Rgba32(128, 128, 128, 255);
        image[1, 0] = new Rgba32(0, 0, 0, 255);
        image[2, 0] = new Rgba32(255, 255, 255, 0);
        using var input = new MemoryStream();
        image.SaveAsPng(input);
        input.Position = 0;
        var art = HaloPixelArt.Load(input, false, default);
        var normal = Assert.Single(art.Convert(128, false));
        var inverted = Assert.Single(art.Convert(128, true));
        Assert.True(normal[112, 0]);
        Assert.False(normal[113, 0]);
        Assert.False(inverted[112, 0]);
        Assert.True(inverted[113, 0]);
        Assert.False(inverted[114, 0]);
        Assert.False(inverted[111, 0]);
        Assert.False(art.Convert(129, false)[0][112, 0]);
    }

    [Fact]
    public void FrameEditsAreNonDestructiveAndKeepTheFirstFilesFormat()
    {
        static HaloPixelArt Art(int start, int count, byte category)
        {
            var frames = Enumerable.Range(start, count).Select(x =>
            {
                var frame = new HaloPixels();
                frame[x, 0] = true;
                return frame;
            }).ToArray();
            return HaloPixelArt.Load(new MemoryStream(HaloPixels.Encode(frames, category * 100, category)), true, default);
        }
        static int[] Order(HaloPixelArt art) => art.Convert(128, false)
            .Select(pixels => Enumerable.Range(0, 256).Single(x => pixels[x, 0])).ToArray();

        var first = Art(0, 1, 4);
        Assert.Null(first.Edit(HaloFrameEdit.Remove, 0, out _));
        Assert.Null(first.Edit(HaloFrameEdit.Back, 0, out _));
        Assert.Null(first.Edit(HaloFrameEdit.Forward, 0, out _));
        var joined = first.Edit(HaloFrameEdit.Append, 0, out var current, Art(1, 2, 2))!;
        Assert.Equal(1, current);
        Assert.Equal(400, joined.Delay);
        Assert.Equal(4, joined.Category);
        var moved = joined.Edit(HaloFrameEdit.Forward, current, out current)!;
        Assert.Equal(2, current);
        Assert.Equal(new[] { 0, 2, 1 }, Order(moved));
        var copy = moved.Edit(HaloFrameEdit.Duplicate, current, out current)!;
        Assert.Equal(3, current);
        Assert.Equal(new[] { 0, 2, 1, 1 }, Order(copy));
        var removed = copy.Edit(HaloFrameEdit.Remove, current, out current)!;
        Assert.Equal(2, current);
        Assert.Equal(new[] { 0, 1, 2 }, Order(removed.Edit(HaloFrameEdit.Back, current, out _)!));
        Assert.Equal(new[] { 0 }, Order(first));
        Assert.Equal(new[] { 0, 1, 2 }, Order(joined));
        var full = first.Edit(HaloFrameEdit.Append, 0, out _, Art(1, 19, 4))!;
        Assert.Equal(20, full.Count);
        Assert.Null(full.Edit(HaloFrameEdit.Duplicate, 0, out _));
        Assert.Null(joined.Edit(HaloFrameEdit.Append, 2, out _, full));
        Assert.Equal(3, joined.Count);
    }

    [Fact]
    public void FullSlotMatchesStudioEncoder()
    {
        // 参考值由 dsh-pixelbar-studio 81835947 的 encode_payload 和 encode_wire_multi
        // 用同一组 20 帧生成，覆盖 160 个记录号、跨字节帧延时和四组垂直位平面。
        var frames = new HaloPixels[20];
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i] = new();
            for (var y = 0; y < 32; y++)
                for (var x = 0; x < 256; x++)
                    frame[x, y] = (x * 3 + y * 7 + i * 11) % 17 < 6;
        }
        var wire = HaloPixels.Encode(frames, 300, 4);
        Assert.Equal("4ADFE5B7B06019B323EE5D0A28BDDAD5FA796201FC89C86DD52994DD3660F08D",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(wire)));
    }
    [Fact]
    public void StudioWireMatchesReferenceRecordsAcrossFrames()
    {
        var a = new HaloPixels();
        a[0, 0] = a[0, 7] = a[128, 8] = a[255, 31] = true;
        var b = new HaloPixels();
        b[0, 1] = true;
        var wire = HaloPixels.Encode([a, b], 100, 4);
        Assert.Equal(2128, wire.Length);
        Assert.Equal(new byte[] { 4, 0, 0, 0, 100, 129 }, wire[..6]);
        Assert.Equal(1, wire[133 * 3 + 5]);
        Assert.Equal(128, wire[1063]);
        Assert.Equal(new byte[] { 4, 0, 8, 0, 100, 2 }, wire[1064..1070]);
        var art = HaloPixelArt.Load(new MemoryStream(wire), true, default);
        Assert.Equal(wire, HaloPixels.Encode(art.Convert(128, false), art.Delay, art.Category));
        wire[1066] = 0;
        Assert.Throws<InvalidDataException>(() => HaloPixels.Decode(wire, out _, out _));
        Assert.Throws<InvalidDataException>(() => HaloPixels.Decode(new byte[1040], out _, out _));
        Assert.Throws<InvalidDataException>(() => HaloPixels.Decode(new byte[1064 * 21], out _, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PetGifRoundTripsThroughImageSharp(bool resting)
    {
        var frames = HaloPixelArt.Cat(resting);
        var data = HaloPixelArt.Gif(frames, 120);
        var art = HaloPixelArt.Load(new MemoryStream(data), false, default);
        Assert.Equal(120, art.Delay);
        Assert.Equal(20, art.Count);
        Assert.Equal(HaloPixels.Encode(frames, 120), HaloPixels.Encode(art.Convert(128, false), 120));
        Assert.False(art.Convert(128, true)[1][12, 27]);
        Assert.NotEqual(HaloPixels.Encode([frames[0]], 120), HaloPixels.Encode([frames[11]], 120));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(20, 0)]
    public void OnlyAnimatedExportsRepeatIndefinitely(int count, int repeat)
    {
        var frames = HaloPixelArt.Cat(false)[..count];
        var data = HaloPixelArt.Gif(frames, 100);
        using var image = Image.Load<Rgba32>(data);
        Assert.Equal(count, image.Frames.Count);
        Assert.Equal((ushort)repeat, image.Metadata.GetGifMetadata().RepeatCount);
    }

    [Fact]
    public void SpectrumUsesActualPcmWithNoStereoCancellation()
    {
        static byte[] Sample(float level)
        {
            using var file = new MemoryStream();
            using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 2)))
                for (int i = 0; i < 4410; i++)
                {
                    var x = (float)Math.Sin(i * Math.Tau * 440 / 44100) * level;
                    writer.WriteSample(x);
                    writer.WriteSample(-x);
                }
            return file.ToArray();
        }
        var fft = HaloSpectrum.FromWave(new MemoryStream(Sample(0.75f)), default);
        var silence = HaloSpectrum.FromWave(new MemoryStream(Sample(0)), default);
        foreach (var bars in new[] { 16, 32, 64 })
            foreach (var style in new[] { 0, 1, 2 })
            {
                var frames = fft.Draw(style, bars, 0);
                Assert.Contains(Enumerable.Range(0, 256), x => frames[0][x, 16]);
                Assert.DoesNotContain(Enumerable.Range(0, 256), x => frames[^1][x, 16]);
                Assert.NotEqual(HaloPixels.Encode(silence.Draw(style, bars, 0), 100), HaloPixels.Encode(frames, 100));
            }
    }

    [Theory]
    [InlineData("1234567890123456789012345")]
    [InlineData("一二三四五六七八九十一二")]
    public void TwelveHourClockWithoutDatePaginatesLongPhrases(string phrase)
    {
        var home = new HaloClockHome();
        home.SetPhrases([phrase]);
        var theme = new HaloClockTheme(Phrases: true) { Face = 2 };
        var first = home.Render(theme, DateTime.UnixEpoch, 0);
        var next = home.Render(theme, DateTime.UnixEpoch, 5000);
        Assert.Equal(phrase, first[9..] + next[9..]);
        Assert.True(Protocol.FitsSinglePacket(first));
        Assert.True(Protocol.DisplayWidth(first) <= 32);
    }

    [Theory]
    [InlineData(0, "22:08  周二 12/22")]
    [InlineData(1, "22:08  12/22 周二")]
    [InlineData(2, "10:08PM  周二 12/22")]
    public void ClockFacesKeepLocalDateAndFit(int face, string left)
    {
        var home = new HaloClockHome();
        home.SetPhrases(["一二三四五六七八"]);
        var text = home.Render(new HaloClockTheme(Date: true, Phrases: true) { Face = face }, new DateTime(2026,12,22,22,8,0), 0);
        Assert.StartsWith(left, text);
        Assert.Contains("一二三四五", text);
        Assert.True(Protocol.FitsSinglePacket(text));
        Assert.True(Protocol.DisplayWidth(text) <= 32);
    }

    [Fact]
    public void VariableGifPreservesBothPartsAndClipBoundary()
    {
        using var gif = new Image<Rgba32>(256, 32);
        for (var i = 0; i < 40; i++)
        {
            var frame = i == 0 ? gif.Frames.RootFrame : gif.Frames.CreateFrame();
            frame.Metadata.GetGifMetadata().FrameDelay = i < 20 ? 5 : 15;
            frame[i, 0] = new(255, 255, 255);
        }
        using var file = new MemoryStream();
        gif.SaveAsGif(file);
        file.Position = 0;
        var source = HaloPixelArt.ReadSource(file, false, default);
        Assert.True(source.NeedsSampling);
        Assert.Equal(4000, source.Duration);
        var sample = source.SelectFrames(false, 0, 4000);
        Assert.Equal(200, sample.Delay);
        var frames = sample.Convert(128, false);
        Assert.Equal(20, frames.Length);
        Assert.True(frames[0][2, 0]); // 100 ms 正好在边界
        Assert.True(frames[4][18, 0]);
        Assert.True(frames[5][20, 0]);
        Assert.True(frames[19][39, 0]);
        Assert.Equal(21280, HaloPixels.Encode(frames, sample.Delay).Length);
        Assert.True(source.SelectFrames(true, 0, 4000).Convert(128, false)[19][19, 0]);
        var clip = source.SelectFrames(false, 1000, 2500, 3, 500);
        Assert.Equal(3, clip.Count);
        Assert.Equal(500, clip.Delay);
        Assert.True(clip.Convert(128, false)[0][21, 0]);
        Assert.Throws<InvalidDataException>(() => source.SelectFrames(false, 2000, 1000));
        Assert.Throws<InvalidDataException>(() => source.SelectFrames(false, 0, 1000, 0));
    }

    [Fact]
    public void LocalProjectKeepsGrayTransparencyOrderAndCategoryWithStrictBounds()
    {
        using var png = new Image<Rgba32>(256, 32);
        png[0, 0] = new(127, 127, 127);
        using var stream = new MemoryStream();
        png.SaveAsPng(stream);
        stream.Position = 0;
        var still = HaloPixelArt.Load(stream, false, default);
        var category = HaloPixelArt.Load(new MemoryStream(HaloPixels.Encode([new()], 120, 6)), true, default);
        var combined = category.Edit(HaloFrameEdit.Append, 0, out _, still)!;
        var bytes = combined.Project(230, 180, true);
        var saved = HaloPixelArt.OpenProject(new MemoryStream(bytes), out int threshold, out bool negative);
        Assert.Equal(180, threshold);
        Assert.True(negative);
        Assert.Equal(230, saved.Delay);
        Assert.Equal(6, saved.Category);
        Assert.True(saved.Convert(127, false)[1][0, 0]);
        Assert.False(saved.Convert(128, false)[1][0, 0]);
        Assert.False(saved.Convert(180, true)[1][1, 0]);
        Assert.Equal(bytes, saved.Project(230, threshold, negative));
        Assert.Throws<InvalidDataException>(() => HaloPixelArt.OpenProject(new MemoryStream(bytes[..^1]), out _, out _));
        bytes[11] = 12;
        Assert.Throws<InvalidDataException>(() => HaloPixelArt.OpenProject(new MemoryStream(bytes), out _, out _));
    }

    [Fact]
    public void WaveSelectionSeeksToInterleavedBlocksAndPadsShortTail()
    {
        using var file = new MemoryStream();
        using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 2)))
            for (int i = 0; i < 3 * 44100; i++)
            {
                var x = i < 88200 ? 0f : 0.5f;
                writer.WriteSample(x);
                writer.WriteSample(-x);
            }
        var data = file.ToArray();
        var clip = HaloWave.Read(new MemoryStream(data), 1999, default);
        Assert.Equal(3000, clip.LengthMs);
        Assert.Equal(0f, clip.Samples[89]);
        Assert.True(clip.Samples[90] > 0 && clip.Samples[91] < 0);
        Assert.Equal(0f, clip.Samples[^1]);
        Assert.Throws<InvalidDataException>(() => HaloWave.Read(new MemoryStream(data), 3000, default));
        Assert.Throws<OperationCanceledException>(() => HaloWave.Read(new MemoryStream(data), 100, new(true)));
    }

    [Fact]
    public void TrialLineSplitsAtGraphemesAndHonorsBothBudgets()
    {
        var line = new string('字', 15) + "e\u0301" + "🌈" + new string('星', 18);
        var layout = HaloRehearsal.Single(line)!;
        Assert.Equal(line, string.Concat(layout.Data.LyricsLines.Select(l => l.PrimaryText)));
        Assert.All(layout.Data.LyricsLines, l =>
        {
            Assert.True(Protocol.FitsSinglePacket(l.PrimaryText));
            Assert.True(Protocol.DisplayWidth(l.PrimaryText) <= 32);
            Assert.False(l.PrimaryText.StartsWith("\u0301"));
        });
        Assert.Contains("48 / 55", HaloRehearsal.Budget(new string('字', 16)));
        Assert.Null(HaloRehearsal.Single("a\tb"));
    }

    [Fact]
    public async Task SilentRehearsalUsesIndependentTimingAndLyricsBeyondDemoLength()
    {
        BetterLyrics.Core.Models.Lyrics.LyricsData source = new([
            new() { StartMs = 0, PrimaryText = "甲" }, new() { StartMs = 38000, PrimaryText = "乙", SecondaryText = "B" }]);
        var snapshot = HaloRehearsal.Capture(new() { DurationMs = 45000 }, source)!;
        source.LyricsLines[1].SecondaryText = "changed";
        using var screen = new HaloScreenSimulator(new() { LyricMode = 1 }, new(), [], HaloPreviewScene.Lyrics, 0, snapshot);
        screen.Seek(39000, 0);
        // 真正的显示引擎会合并 30 ms 内的定位，不能在 SendLyric 返回时就读取屏幕。
        async Task WaitFor(string text, long now)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (screen.Render(DateTime.Now, now).Text != text) await Task.Delay(10, timeout.Token);
        }
        await WaitFor("B", 0);
        Assert.Equal(39000, screen.PositionMs);
        await WaitFor("甲", 6000);
    }
}
