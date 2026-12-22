using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 角色只保留合成所需的单色帧。配方不引用路径，也不执行脚本。
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record HaloSceneRecipe(int Version, string Banner, HaloScenery Background, int Actors,
    int Speed, int Interval, byte[]? Sprites)
{
    private HaloPixels[]? Validate()
    {
        if (Version != 1 || Banner is not { Length: <= 32 } || Banner.Any(char.IsControl) ||
            Protocol.DisplayWidth(Banner) > 32 || !Enum.IsDefined(Background) || Actors is < 0 or > 3 ||
            Speed is < 1 or > 4 || Interval is < 50 or > 1000 ||
            Actors == 0 && (Sprites != null || Background == HaloScenery.None && string.IsNullOrWhiteSpace(Banner)))
            throw new InvalidDataException();
        return Sprites == null ? null : HaloPixels.Decode(Sprites, out _, out _);
    }

    public byte[] Save()
    {
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this, HaloSceneJson.Default.HaloSceneRecipe);
    }

    public static HaloSceneRecipe Open(Stream input)
    {
        byte[] data = new byte[32769];
        int size = input.ReadAtLeast(data, data.Length, false);
        if (size == data.Length) throw new InvalidDataException();
        var recipe = JsonSerializer.Deserialize(data.AsSpan(0, size), HaloSceneJson.Default.HaloSceneRecipe)
            ?? throw new InvalidDataException();
        recipe.Validate();
        return recipe;
    }

    public HaloPixelArt Render(Func<string, HaloPixels> lettering)
    {
        var sprites = Validate();
        var text = string.IsNullOrWhiteSpace(Banner) ? null : lettering(Banner);
        return HaloPixelArt.Compose(text, sprites, Actors, Background, Speed);
    }

    // 自检走正式编解码路径，在内存中比对每帧的点阵和时间量化结果。
    public static string Check(HaloPixelArt art, int interval, int threshold, bool invert)
    {
        var frames = art.Convert(threshold, invert);
        var wire = HaloPixels.Encode(frames, interval, art.Category);
        var decoded = HaloPixels.Decode(wire, out int delay, out byte category);
        if (!wire.AsSpan().SequenceEqual(HaloPixels.Encode(decoded, delay, category))) throw new InvalidDataException();
        var project = art.Project(interval, threshold, invert);
        var reopened = HaloPixelArt.OpenProject(new MemoryStream(project), out int cut, out bool negative);
        if (!project.AsSpan().SequenceEqual(reopened.Project(reopened.Delay, cut, negative))) throw new InvalidDataException();
        int gifDelay = (interval + 5) / 10 * 10;
        var gif = HaloPixelArt.ReadSource(new MemoryStream(HaloPixelArt.Gif(frames, interval)), false, CancellationToken.None);
        if (gif.Delay != gifDelay || gif.Duration != gifDelay * frames.Length ||
            !wire.AsSpan().SequenceEqual(HaloPixels.Encode(gif.Convert(128, false), interval, category)))
            throw new InvalidDataException();
        int empty = frames.Count(frame => frame.Empty);
        var warning = empty == 0 ? "" : $" · 空白 {empty} 帧";
        return $"工程、GIF 和点阵回读一致 · {frames.Length} 帧 · {wire.Length:N0} 字节点阵 · GIF 每帧 {gifDelay} ms{warning}";
    }
}

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true, WriteIndented = true)]
[JsonSerializable(typeof(HaloSceneRecipe))]
internal partial class HaloSceneJson : JsonSerializerContext { }
