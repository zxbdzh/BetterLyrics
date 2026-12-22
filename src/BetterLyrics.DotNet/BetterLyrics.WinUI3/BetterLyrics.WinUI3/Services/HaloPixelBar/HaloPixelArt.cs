using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.IO;
using System.Threading;
using static BetterLyrics.WinUI3.Services.HaloPixelBar.HaloPixels;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloFrameEdit { Append, Duplicate, Remove, Back, Forward }

// 像素作品保留原始灰度，改阈值或反色无需重读文件。负值保留透明背景。
internal sealed class HaloPixelArt
{
    private readonly short[][] _masks;
    public int Count => _masks.Length;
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
    private HaloPixelArt(HaloPixelArt source, short[][] masks)
    {
        _masks = masks;
        Delay = source.Delay;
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

        var options = new DecoderOptions { MaxFrames = Limit };
        var info = Image.Identify(options, file);
        if (info.Metadata.DecodedImageFormat?.Name is not ("PNG" or "GIF") ||
            (long)info.Width * info.Height * Math.Clamp(info.FrameMetadataCollection.Count, 1, Limit) > 16_000_000 ||
            info.Width > 4096 || info.Height > 4096) throw new InvalidDataException();
        file.Position = 0;
        token.ThrowIfCancellationRequested();
        using var image = Image.Load<Rgba32>(options, file);
        image.Mutate(x => x.Resize(new ResizeOptions
        {
            Mode = ResizeMode.Max, Size = new Size(Width, Height), Sampler = KnownResamplers.Box
        }));
        var duration = image.Frames.RootFrame.Metadata.GetGifMetadata().FrameDelay * 10;
        var result = new HaloPixelArt(image.Frames.Count, duration > 0 ? Math.Clamp(duration, 50, 1000) : 100); // 设备格式使用统一帧间隔。
        for (var f = 0; f < result.Count; f++)
        {
            token.ThrowIfCancellationRequested();
            var frame = image.Frames[f];
            var mask = result._masks[f];
            for (var y = 0; y < image.Height; y++)
                for (var x = 0; x < image.Width; x++)
                {
                    var pixel = frame[x, y];
                    if (pixel.A < 128) continue;
                    var index = (y + (Height - image.Height) / 2) * Width + x + (Width - image.Width) / 2;
                    mask[index] = (short)((299 * pixel.R + 587 * pixel.G + 114 * pixel.B) / 1000);
                }
        }
        return result;
    }

    public static byte[] Gif(HaloPixels[] frames, int delay)
    {
        using var gif = new Image<Rgba32>(Width, Height);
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
