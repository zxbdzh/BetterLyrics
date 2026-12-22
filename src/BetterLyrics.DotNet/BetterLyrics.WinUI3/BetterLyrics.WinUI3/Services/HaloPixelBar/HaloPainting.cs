using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using static BetterLyrics.WinUI3.Services.HaloPixelBar.HaloPixels;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloTool { Pen, Eraser, Line, Rectangle, Fill, Move }
internal enum HaloScenery { None, Stars, Rain, Snow, Hills }

internal sealed partial class HaloPixelArt
{
    public static HaloPixelArt Blank() => new(1);

    // 保留没有改动的帧。即使从同一帧复制出两个引用，画笔也不会改到原作。
    private HaloPixelArt Replace(int index, short[] mask)
    {
        var next = (short[][])_masks.Clone();
        next[index] = mask;
        return new(this, next);
    }

    public HaloPixelArt Paint(int index, HaloTool tool, IReadOnlyList<(int X, int Y)> path, bool invert)
    {
        if (path.Count == 0 || path.Any(p => (uint)p.X >= Width || (uint)p.Y >= Height)) return this;
        var original = _masks[index];
        var mask = (short[])original.Clone();
        var (x, y) = path[0];
        var (u, v) = path[^1];
        short ink = tool == HaloTool.Eraser ? (short)-1 : invert ? (short)0 : (short)255;
        void Line(int a, int b, int c, int d)
        {
            var n = Math.Max(1, Math.Max(Math.Abs(c - a), Math.Abs(d - b)));
            for (int i = 0; i <= n; i++)
                mask[((b * (n - i) + d * i + n / 2) / n) * Width + (a * (n - i) + c * i + n / 2) / n] = ink;
        }
        switch (tool)
        {
            case HaloTool.Move:
                Array.Fill(mask, (short)-1);
                for (int i = 0; i < original.Length; i++)
                {
                    int dx = i % Width + u - x, dy = i / Width + v - y;
                    if ((uint)dx < Width && (uint)dy < Height) mask[dy * Width + dx] = original[i];
                }
                break;
            case HaloTool.Fill:
                int origin = y * Width + x;
                var color = mask[origin];
                if (color == ink) return this;
                Stack<int> seeds = new();
                seeds.Push(origin);
                while (seeds.TryPop(out var p))
                {
                    if (mask[p] != color) continue;
                    mask[p] = ink;
                    if (p % Width > 0) seeds.Push(p - 1);
                    if (p % Width < Width - 1) seeds.Push(p + 1);
                    if (p >= Width) seeds.Push(p - Width);
                    if (p < mask.Length - Width) seeds.Push(p + Width);
                }
                break;
            case HaloTool.Line: Line(x, y, u, v); break;
            case HaloTool.Rectangle:
                Line(x, y, x, v); Line(u, y, u, v); Line(x, y, u, y); Line(x, v, u, v);
                break;
            default:
                foreach (var p in path) { Line(x, y, p.X, p.Y); (x, y) = p; }
                break;
        }
        return original.AsSpan().SequenceEqual(mask) ? this : Replace(index, mask);
    }

    public HaloPixelArt Transform(int index, string action)
    {
        var next = new short[Width * Height];
        for (int i = 0; i < next.Length; i++)
            next[i] = action switch
            {
                "FlipX" => _masks[index][i / Width * Width + Width - 1 - i % Width],
                "FlipY" => _masks[index][(Height - 1 - i / Width) * Width + i % Width],
                "Clear" => (short)-1,
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
        return Replace(index, next);
    }

    public HaloPixelArt Paste(int index, HaloPixelArt source, int frame) => Replace(index, source._masks[frame]);

    // Floyd–Steinberg。透明边界不传递误差，反色时保留原来的空白。
    public HaloPixelArt Dither(int threshold)
    {
        var output = new HaloPixelArt(Count, Delay, Category);
        for (int f = 0; f < Count; f++)
        {
            var values = Array.ConvertAll(_masks[f], gray => (float)gray);
            for (int i = 0; i < values.Length; i++)
            {
                if (_masks[f][i] < 0) continue;
                short result = values[i] >= threshold ? (short)255 : (short)0;
                output._masks[f][i] = result;
                var error = (values[i] - result) / 16;
                if (i % Width < Width - 1) values[i + 1] += 7 * error;
                if (i + Width >= values.Length) continue;
                if (i % Width > 0) values[i + Width - 1] += 3 * error;
                values[i + Width] += 5 * error;
                if (i % Width < Width - 1) values[i + Width + 1] += error;
            }
        }
        return output;
    }

    public static HaloPixelArt Sheet(Stream file, int columns, int rows, CancellationToken token)
    {
        if (columns is < 1 or > Limit || rows is < 1 or > Limit || columns * rows > Limit || file.Length is <= 0 or > 12 * 1024 * 1024)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        var info = Image.Identify(new DecoderOptions { MaxFrames = 2 }, file);
        if (info.Metadata.DecodedImageFormat?.Name != "PNG" || info.Width % columns != 0 || info.Height % rows != 0 ||
            info.FrameMetadataCollection.Count > 1 || info.Width > 4096 || info.Height > 4096 || (long)info.Width * info.Height > 16_000_000)
            throw new InvalidDataException();
        file.Position = 0;
        using var image = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, file);
        int w = image.Width / columns, h = image.Height / rows;
        var result = new HaloPixelArt(columns * rows);
        var scale = Math.Min(Width / (double)w, Height / (double)h);
        int cw = Math.Max(1, (int)Math.Round(w * scale)), ch = Math.Max(1, (int)Math.Round(h * scale));
        image.Mutate(c => c.Resize(cw * columns, ch * rows, KnownResamplers.NearestNeighbor));
        for (int f = 0; f < result.Count; f++)
        {
            token.ThrowIfCancellationRequested();
            for (int y = 0; y < ch; y++)
                for (int x = 0; x < cw; x++)
                {
                    var p = image[cw * (f % columns) + x, ch * (f / columns) + y];
                    if (p.A >= 128) result._masks[f][(y + (Height - ch) / 2) * Width + (Width - cw) / 2 + x] = Gray(p);
                }
        }
        return result;
    }

    private static short Gray(Rgba32 pixel) => (short)((299 * pixel.R + 587 * pixel.G + 114 * pixel.B) / 1000);

    // 借鉴 Studio 的原地行走与背景视差。以帧数为周期，首尾不重复暂停。
    public static HaloPixelArt Compose(HaloPixels? text, HaloPixels[]? sprites, int actors, HaloScenery scene, int speed)
    {
        if (actors is < 0 or > 3 || speed is < 1 or > 4 || sprites is { Length: 0 }) throw new ArgumentOutOfRangeException();
        bool cats = sprites == null;
        sprites ??= Cat(false);
        int left = Width, right = -1;
        foreach (var frame in sprites)
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    if (frame[x, y] && (!cats || x is > 103 and < 150 && y is >= 8 and < 27))
                        (left, right) = (Math.Min(x, left), Math.Max(x, right));
        // 在文字坐标系中预留一圈透明点。左右回卷，顶部和底部不相接。
        var lettering = new List<(int X, int Y, short Value)>();
        if (text != null)
        {
            var outline = new HaloPixels();
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    if (text[x, y])
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                                outline[(x + dx + Width) % Width, y + dy] = true;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    if (outline[x, y]) lettering.Add((x, y, text[x, y] ? (short)255 : (short)-1));
        }
        var art = new HaloPixelArt(Limit);
        for (int f = 0; f < Limit; f++)
        {
            var mask = art._masks[f];
            int phase = f * speed;
            void Dot(int x, int y) => mask[(y & 31) * Width + (x & 255)] = 255;
            if (scene == HaloScenery.Hills)
            {
                for (int x = 0; x < Width; x++)
                {
                    int off = x + phase * 64 / Limit;
                    Dot(x, 21 + (int)Math.Round(4 * Math.Sin(off * Math.Tau / 64)));
                    if ((x + phase * 32 / Limit) % 8 < 5) Dot(x, 30);
                }
            }
            else if (scene != HaloScenery.None)
            {
                var random = new Random(381);
                for (int i = 0; i < 60; i++)
                {
                    int x = random.Next(Width), y = random.Next(Height);
                    if (scene == HaloScenery.Stars)
                    {
                        Dot(x, y);
                        if ((i + phase) % 10 < 2) { Dot(x + 1, y); Dot(x - 1, y); Dot(x, y - 1); Dot(x, y + 1); }
                    }
                    else if (scene == HaloScenery.Rain)
                        for (int d = 0; d < 3; d++) Dot(x, y + phase * 64 / Limit + d);
                    else Dot(x + (int)Math.Round(Math.Sin(phase * Math.Tau / Limit + i) * 2), y + phase * 32 / Limit);
                }
            }
            for (int a = 0; a < actors && right >= left; a++)
            {
                var sprite = sprites[((phase + a * 3) % Limit) * sprites.Length / Limit];
                var w = Math.Min(Width / actors, right - left + 1);
                int center = (a * 2 + 1) * Width / (2 * actors);
                for (int y = cats ? 8 : 0; y < (cats ? 27 : Height); y++)
                    for (int x = 0; x < w; x++)
                        if (sprite[left + x * (right - left + 1) / w, y]) Dot(center - w / 2 + x, y);
            }
            int shift = phase * Width / Limit;
            foreach (var dot in lettering)
                mask[dot.Y * Width + ((dot.X - shift) & 255)] = dot.Value;
        }
        return art;
    }
}
