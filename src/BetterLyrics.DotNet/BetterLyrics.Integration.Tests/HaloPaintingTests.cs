using BetterLyrics.WinUI3.Services.HaloPixelBar;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloPaintingTests
{
    [Fact]
    public void PaintDoesNotMutateCopyOrUndoSource()
    {
        var original = HaloPixelArt.Blank();
        var copy = original.Edit(HaloFrameEdit.Duplicate, 0, out var index)!;
        var art = copy.Paint(index, HaloTool.Pen, [(0, 0), (255, 31)], false);
        var frames = art.Convert(128, false);
        Assert.True(frames[1][128, 16]);
        Assert.False(frames[0][128, 16]);
        Assert.False(copy.Convert(128, false)[1][128, 16]);
        Assert.True(art.Paste(0, art, index).Transform(0, "FlipX").Convert(128, false)[0][0, 31]);
        Assert.True(art.Transform(1, "FlipY").Convert(128, false)[1][255, 0]);
        Assert.False(art.Paint(index, HaloTool.Eraser, [(255, 31)], false).Convert(128, false)[1][255, 31]);
        Assert.Same(art, art.Paint(index, HaloTool.Line, [(-1, 1)], false));
    }

    [Fact]
    public void FillIsBoundedAndMovingClipsInsteadOfWrapping()
    {
        var art = HaloPixelArt.Blank().Paint(0, HaloTool.Rectangle, [(0, 1), (10, 8)], true)
            .Paint(0, HaloTool.Fill, [(2, 2)], true).Paint(0, HaloTool.Move, [(5, 2), (3, 2)], true);
        var pixels = art.Convert(128, true)[0];
        Assert.True(pixels[2, 3]);
        Assert.False(pixels[9, 1]);
        Assert.False(pixels[255, 1]);
        Assert.False(art.Transform(0, "Clear").Convert(128, true)[0][0, 1]);
        Assert.True(HaloPixelArt.Blank().Paint(0, HaloTool.Fill, [(0, 0)], false).Convert(128, false)[0][255, 31]);
    }

    [Fact]
    public void SheetIsRowMajorAndDitherKeepsTransparency()
    {
        using var image = new Image<Rgba32>(4, 4);
        image[0, 0] = new Rgba32(255, 255, 255);
        image[3, 0] = new Rgba32(255, 255, 255);
        image[0, 3] = new Rgba32(128, 128, 128);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        stream.Position = 0;
        var art = HaloPixelArt.Sheet(stream, 2, 2, default).Dither(128);
        var frames = art.Convert(128, false);
        Assert.True(frames[0][112, 0]);
        Assert.True(frames[1][143, 0]);
        Assert.NotEqual(frames[2][112, 16], frames[2][113, 16]);
        Assert.False(art.Convert(128, true)[3][130, 17]);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => HaloPixelArt.Sheet(stream, 3, 2, default));
        Assert.Throws<InvalidDataException>(() => HaloPixelArt.Sheet(stream, 7, 3, default));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public void ScenesFitStudioAndKeepMoving(int scene)
    {
        var title = new HaloPixels { [4, 0] = true };
        var art = HaloPixelArt.Compose(title, null, 3, (HaloScenery)scene, 1);
        var frames = art.Convert(128, false);
        Assert.True(frames[0][4, 0]);
        Assert.True(frames[10][132, 0]);
        Assert.Equal(21280, HaloPixels.Encode(frames, 100).Length);
        using var project = new MemoryStream(art.Project(130, 128, false));
        Assert.Equal(HaloPixels.Encode(frames, 130), HaloPixels.Encode(HaloPixelArt.OpenProject(project, out _, out _).Convert(128, false), 130));
    }

    [Fact]
    public void ShelfCannotOverwriteUnexpectedContentOrLoadPartialProject()
    {
        var shelf = new HaloArtShelf();
        var item = new HaloArtShelf.Artwork("海边", HaloPixelArt.Blank(), 230, 172, true);
        Assert.True(shelf.Put(7, item, null));
        Assert.False(shelf.Put(7, null, null));
        var bytes = shelf.Save();
        var restored = HaloArtShelf.Open(new MemoryStream(bytes));
        Assert.Equal(bytes, restored.Save());
        Assert.Equal(230, restored[7]!.Delay);
        Assert.True(restored[7]!.Invert);
        Assert.Throws<InvalidDataException>(() => HaloArtShelf.Open(new MemoryStream(bytes[..^1])));
        Assert.True(shelf.Put(7, null, item));
    }

    [Fact]
    public async Task FailedReplacementPreservesOriginalAndCleansTemporaryFile()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "book.halokit");
        await HaloLocalFile.SaveAsync(path, [1]);
        await HaloLocalFile.SaveAsync(path, [2]);
        Assert.Equal(2, Assert.Single(File.ReadAllBytes(path)));
        if (OperatingSystem.IsWindows())
        {
            using (var held = File.OpenRead(path))
                Assert.True(await Record.ExceptionAsync(() => HaloLocalFile.SaveAsync(path, [3])) is IOException or UnauthorizedAccessException);
            Assert.Equal(2, Assert.Single(File.ReadAllBytes(path)));
            Assert.Single(Directory.GetFiles(folder.Path));
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
