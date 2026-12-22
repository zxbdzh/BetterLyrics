using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using static BetterLyrics.WinUI3.Services.HaloPixelBar.HaloPixels;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloFrameEdit { Append, Duplicate, Remove, Back, Forward }

// 像素作品保留原始灰度，改阈值或反色无需重读文件。负值保留透明背景。
internal sealed partial class HaloPixelArt
{
    private readonly short[][] _masks;
    public int Count => _masks.Length;
    private int[] _ends = [];
    public bool UsedFallback { get; private set; }
    public bool HeadOnly { get; private set; }
    public int Duration => _ends.Length == 0 ? Count * Delay : _ends[^1];
    public bool NeedsSampling => HeadOnly || UsedFallback || Count > Limit ||
        _ends.Where((end, index) => end != (index + 1) * Delay).Any();
    public int Delay { get; }
    public byte Category { get; }

    private HaloPixelArt(int count, int delay = 100, byte category = 2)
    {
        _masks = new short[count][];
        for (var i = 0; i < count; i++)
        {
            _masks[i] = new short[Width * Height];
            Array.Fill(_masks[i], (short)-1);
        }
        Delay = delay;
        Category = category;
    }

    // 解码后灰度和透明度不再变化。每次只复制帧引用，撤销无需重新解码。
    private HaloPixelArt(HaloPixelArt source, short[][] masks, int? delay = null)
    {
        _masks = masks;
        Delay = delay ?? source.Delay;
        Category = source.Category;
    }

    internal HaloPixelArt? Edit(HaloFrameEdit edit, int index, out int selected, HaloPixelArt? extra = null)
    {
        selected = index;
        if ((uint)index >= Count) return null;
        var frames = new System.Collections.Generic.List<short[]>(_masks);
        switch (edit)
        {
            case HaloFrameEdit.Append when extra != null && Count + extra.Count <= Limit:
                selected = Count;
                frames.AddRange(extra._masks);
                break;
            case HaloFrameEdit.Duplicate when Count < Limit:
                selected++;
                frames.Insert(selected, frames[index]);
                break;
            case HaloFrameEdit.Remove when Count > 1:
                frames.RemoveAt(index);
                selected = Math.Min(index, frames.Count - 1);
                break;
            case HaloFrameEdit.Back when index > 0:
            case HaloFrameEdit.Forward when index + 1 < Count:
                selected += edit == HaloFrameEdit.Back ? -1 : 1;
                (frames[index], frames[selected]) = (frames[selected], frames[index]);
                break;
            default:
                return null;
        }
        return new(this, frames.ToArray());
    }

    public HaloPixels[] Convert(int threshold, bool invert)
    {
        var result = new HaloPixels[Count];
        for (var f = 0; f < Count; f++)
        {
            var frame = result[f] = new();
            var mask = _masks[f];
            for (var i = 0; i < mask.Length; i++)
                if (mask[i] >= 0 && (mask[i] >= threshold) != invert) frame[i % Width, i / Width] = true;
        }
        return result;
    }

    public static HaloPixelArt Load(Stream file, bool wire, CancellationToken token)
    {
        var art = ReadSource(file, wire, token);
        return art.NeedsSampling ? art.SelectFrames(art.HeadOnly, 0, art.Duration) : art;
    }

    // 单独保留源帧时间轴，只有确认后的选段才进入编辑器。超出预算只能预览开头。
    public static HaloPixelArt ReadSource(Stream file, bool wire, CancellationToken token, bool nearest = false)
    {
        token.ThrowIfCancellationRequested();
        if (file.Length is <= 0 or > 12 * 1024 * 1024) throw new InvalidDataException();
        if (wire)
        {
            if (file.Length > FrameSize * Limit) throw new InvalidDataException();
            var data = new byte[file.Length];
            file.ReadExactly(data);
            var frames = Decode(data, out var delay, out var category);
            var art = new HaloPixelArt(frames.Length, delay, category);
            for (var f = 0; f < frames.Length; f++)
                for (var i = 0; i < Width * Height; i++)
                    art._masks[f][i] = (short)(frames[f][i % Width, i / Width] ? 255 : 0);
            return art;
        }

        // 限制解码前的总像素；用多读一帧元数据来识别超限，而非静默截断。
        const int sourceLimit = 240;
        var info = Image.Identify(new DecoderOptions { MaxFrames = sourceLimit + 1 }, file);
        var pixels = (long)info.Width * info.Height;
        if (info.Metadata.DecodedImageFormat?.Name is not ("PNG" or "GIF") || pixels <= 0 ||
            info.Width > 4096 || info.Height > 4096) throw new InvalidDataException();
        var count = Math.Max(1, info.FrameMetadataCollection.Count);
        bool headOnly = count > sourceLimit || pixels * count > 16_000_000;
        var max = headOnly ? Math.Min(Limit, count) : count;
        if (pixels * max > 16_000_000) throw new InvalidDataException();
        file.Position = 0;
        token.ThrowIfCancellationRequested();
        using var image = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = (uint)max }, file);
        token.ThrowIfCancellationRequested();
        image.Mutate(x => x.Resize(new ResizeOptions
        {
            Mode = ResizeMode.Max, Size = new Size(Width, Height), Sampler = nearest ? KnownResamplers.NearestNeighbor : KnownResamplers.Box
        }));
        var duration = image.Frames.RootFrame.Metadata.GetGifMetadata().FrameDelay * 10;
        var result = new HaloPixelArt(image.Frames.Count, duration > 0 ? Math.Clamp(duration, 50, 1000) : 100)
        {
            HeadOnly = headOnly,
            _ends = new int[image.Frames.Count]
        };
        int elapsed = 0;
        for (var f = 0; f < result.Count; f++)
        {
            token.ThrowIfCancellationRequested();
            var frame = image.Frames[f];
            int ms = frame.Metadata.GetGifMetadata().FrameDelay * 10;
            if (ms <= 0 && info.Metadata.DecodedImageFormat.Name == "GIF") result.UsedFallback = true;
            elapsed = checked(elapsed + (ms <= 0 ? 100 : ms));
            result._ends[f] = elapsed;
            var mask = result._masks[f];
            for (var y = 0; y < image.Height; y++)
                for (var x = 0; x < image.Width; x++)
                {
                    var pixel = frame[x, y];
                    if (pixel.A < 128) continue;
                    var index = (y + (Height - image.Height) / 2) * Width + x + (Width - image.Width) / 2;
                    mask[index] = Gray(pixel);
                }
        }
        return result;
    }

    // 等距时间段中点，恰好落在帧边界时取下一帧；整数运算避免临界点漂移。
    public HaloPixelArt SelectFrames(bool head, int from, int until, int capacity = Limit, int? appendDelay = null)
    {
        if (capacity is < 1 or > Limit || from < 0 || until <= from || until > Duration ||
            !head && HeadOnly || appendDelay is < 50 or > 1000) throw new InvalidDataException();
        int span = until - from;
        int count = head ? Math.Min(capacity, Count) : Math.Min(capacity,
            appendDelay.HasValue ? Math.Max(1, (span + appendDelay.Value / 2) / appendDelay.Value)
                : Math.Clamp((span + 25) / 50, 1, Limit));
        int delay = appendDelay ?? (head ? Delay : Math.Clamp((span + 5 * count) / (10 * count), 5, 100) * 10);
        var output = new HaloPixelArt(this, new short[count][], delay);
        int j = 0;
        for (int i = 0; i < count; i++)
        {
            var midpoint = from + (long)(2 * i + 1) * span / (2 * count);
            if (!head)
                while (j + 1 < Count && (_ends.Length == 0 ? (j + 1) * Delay : _ends[j]) <= midpoint) j++;
            output._masks[i] = _masks[head ? i : j];
        }
        return output;
    }

    // HAP1: 帧数、类别、间隔、阈值、反色；逐像素有符号灰度，-1 表示透明。不存路径。
    public byte[] Project(int delay, int threshold, bool invert)
    {
        if (Count > Limit || threshold is < 1 or > 255 || delay is < 50 or > 1000) throw new InvalidDataException();
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, Encoding.UTF8, true);
        output.Write("HAP1"u8);
        output.Write((byte)Count);
        output.Write(Category);
        output.Write((ushort)delay);
        output.Write((byte)threshold);
        output.Write(invert);
        foreach (var mask in _masks)
            foreach (short value in mask) output.Write(value);
        return stream.ToArray();
    }

    public static HaloPixelArt OpenProject(Stream stream, out int threshold, out bool invert)
    {
        using var input = new BinaryReader(stream, Encoding.UTF8, true);
        if (!input.ReadBytes(4).AsSpan().SequenceEqual("HAP1"u8)) throw new InvalidDataException();
        var count = input.ReadByte();
        var category = input.ReadByte();
        var delay = input.ReadUInt16();
        threshold = input.ReadByte();
        var flags = input.ReadByte();
        if (count is < 1 or > Limit || category is < 1 or > 8 || threshold == 0 || flags > 1 ||
            delay is < 50 or > 1000 || stream.Length != 10 + count * Width * Height * 2) throw new InvalidDataException();
        invert = flags == 1;
        var art = new HaloPixelArt(count, delay, category);
        foreach (var mask in art._masks)
            for (int i = 0; i < mask.Length; i++)
            {
                var gray = input.ReadInt16();
                if (gray is < -1 or > 255) throw new InvalidDataException();
                mask[i] = gray;
            }
        return art;
    }

    public static byte[] Gif(HaloPixels[] frames, int delay)
    {
        using var gif = new Image<Rgba32>(Width, Height);
        // ImageSharp 默认只播一遍。多帧作品应与模拟器一样循环，单帧保持静图。
        if (frames.Length > 1) gif.Metadata.GetGifMetadata().RepeatCount = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = i == 0 ? gif.Frames.RootFrame : gif.Frames.CreateFrame();
            frame.Metadata.GetGifMetadata().FrameDelay = Math.Max(1, (delay + 5) / 10);
            for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                    frame[x, y] = frames[i][x, y] ? new Rgba32(255, 255, 255) : new Rgba32(0, 0, 0);
        }
        using var output = new MemoryStream();
        gif.SaveAsGif(output);
        return output.ToArray();
    }

    // 原创逐帧小猫。腿、尾巴、眼睛各自按步态变化，远处星星和近景地面以不同速度回卷。
    public static HaloPixels[] Cat(bool resting)
    {
        var result = new HaloPixels[Limit];
        for (var f = 0; f < Limit; f++)
        {
            var frame = result[f] = new();
            int step = f % 10, bounce = resting ? f < 10 ? 1 : 0 : step % 5 < 2 ? 0 : 1;
            var cx = 121;
            var cy = 12 + bounce + (resting ? 3 : 0);
            for (var i = 0; i < 16; i++)
            {
                int x = (i * 16 + 256 - (resting ? 0 : f * 16 / Limit)) % 256;
                int y = 3 + (int)Math.Round(6 * (1 + Math.Sin(x * Math.Tau / 128)));
                if (x is > 92 and < 165) continue;
                frame[x, y] = true;
                if ((x / 32 * 5 + f) % 20 < 6)
                    for (var d = -1; d <= 1; d++) frame[x + d, y] = frame[x, y + d] = true;
            }
            for (var x = 0; x < Width; x++)
            {
                int dx = (x + (resting ? 0 : f * 32 / Limit)) % 32;
                if (dx != 1) frame[x, 27] = true;
                if (dx is 7 or 8 or 23) frame[x, 30] = true;
                if (dx is 24 or 26 && x is < 95 or > 165) frame[x, 26] = true;
            }
            for (var y = 0; y <= 8; y++)
                for (var x = 0; x < 22; x++)
                    if (x > Math.Abs(y - 4) / 2 && x < 21 - Math.Abs(y - 4) / 2)
                        frame[cx + x, cy + y + 3] = true;
            for (var x = 0; x < 13; x++)
                for (var y = -3; y < 9; y++)
                    if ((y >= 0 || x >= 1 && x <= 4 + y || x <= 11 && x >= 8 - y) &&
                        (y < 7 || x is >= 2 and <= 10))
                        frame[cx + 13 + x, cy + y] = true;
            foreach (var x in new[] { 17, 23 })
            {
                frame[cx + x, cy + 3] = false;
                if (resting || f == 8) frame[cx + x - 1, cy + 3] = false;
                else frame[cx + x, cy + 4] = false;
            }
            frame[cx + 20, cy + 5] = false;
            for (var i = 0; i <= 12; i++)
            {
                var y = cy + 7 - (int)Math.Round(Math.Sin(i / 12d * Math.PI / 2) *
                    (resting ? 2 : 8 + 3 * Math.Sin(f * Math.Tau / Limit)));
                frame[cx + 3 - i, y] = frame[cx + 3 - i, y - 1] = true;
            }
            if (!resting)
                for (var leg = 0; leg < 4; leg++)
                {
                    var phase = Math.Tau * (step / 10d + (leg is 1 or 2 ? 0.5 : 0));
                    var foot = cx + 3 + leg % 2 * 4 + leg / 2 * 10 + (int)Math.Round(2 * Math.Sin(phase));
                    for (int y = cy + 11; y <= (Math.Cos(phase) > 0.5 ? 24 : 26); y++)
                        frame[foot, y] = frame[foot + 1, y] = true;
                }
        }
        return result;
    }
}
