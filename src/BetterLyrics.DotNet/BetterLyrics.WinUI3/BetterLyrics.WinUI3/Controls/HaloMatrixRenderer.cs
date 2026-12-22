using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using static BetterLyrics.WinUI3.Services.HaloPixelBar.HaloScreenFrame;

namespace BetterLyrics.WinUI3.Controls;

internal static class HaloMatrixRenderer
{
    // 按实拍校准数字的笔画和留白。其余字符用本机字体栅格化，不依赖设备或随包字体。
    private static ReadOnlySpan<byte> ClockGlyph(int value) => value switch
    {
        '0' => [0x38, 0x6c, 0xc6, 0xc6, 0xd6, 0xd6, 0xc6, 0xc6, 0x6c, 0x38],
        '1' => [0x18, 0x38, 0x78, 0x18, 0x18, 0x18, 0x18, 0x18, 0x18, 0x7e],
        '2' => [0x7c, 0xc6, 0x06, 0x0c, 0x18, 0x30, 0x60, 0xc0, 0xc6, 0xfe],
        '3' => [0x7c, 0xc6, 0x06, 0x06, 0x3c, 0x06, 0x06, 0x06, 0xc6, 0x7c],
        '4' => [0x0c, 0x1c, 0x3c, 0x6c, 0xcc, 0xfe, 0x0c, 0x0c, 0x0c, 0x1e],
        '5' => [0xfe, 0xc0, 0xc0, 0xfc, 0x06, 0x06, 0x06, 0x06, 0xc6, 0x7c],
        '6' => [0x3c, 0x60, 0xc0, 0xc0, 0xfc, 0xc6, 0xc6, 0xc6, 0xc6, 0x7c],
        '7' => [0xfe, 0xc6, 0x06, 0x0c, 0x18, 0x30, 0x30, 0x30, 0x30, 0x30],
        '8' => [0x7c, 0xc6, 0xc6, 0xc6, 0x7c, 0xc6, 0xc6, 0xc6, 0xc6, 0x7c],
        '9' => [0x7c, 0xc6, 0xc6, 0xc6, 0xc6, 0x7e, 0x06, 0x06, 0x0c, 0x78],
        ':' => [0, 0, 0x18, 0x18, 0, 0, 0x18, 0x18, 0, 0],
        '/' => [0, 0, 0x02, 0x06, 0x0c, 0x18, 0x30, 0x60, 0xc0, 0x80],
        _ => []
    };

    private static Windows.UI.Color[] RenderText(HaloScreenFrame frame)
    {
        // 固定 96 DPI，逐字定位以免系统字距、缩放或替代字体改变后续内容的位置。
        using var target = new CanvasRenderTarget(CanvasDevice.GetSharedDevice(true), Width, Height, 96);
        using var format = new CanvasTextFormat
        {
            FontFamily = "SimSun", FontSize = 16, WordWrapping = CanvasWordWrapping.NoWrap,
            HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center,
            Options = CanvasDrawTextOptions.Clip
        };
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Colors.Transparent);
            ds.TextAntialiasing = CanvasTextAntialiasing.Aliased;
            var left = frame.Left;
            foreach (var rune in frame.Text.EnumerateRunes())
            {
                var width = Protocol.RuneWidth(rune) * CellWidth;
                if (left + width > Width) break;
                var glyph = ClockGlyph(rune.Value);
                if (glyph.IsEmpty)
                    // 宋体的半角字母、百分号基线偏低，和旁边的点阵数字对齐。
                    ds.DrawText(rune.ToString(), new Rect(left, rune.IsAscii ? 6 : 8, width, 16), Colors.White, format);
                else
                    for (var y = 0; y < glyph.Length; y++)
                        for (var x = 0; x < CellWidth; x++)
                            if ((glyph[y] & (0x80 >> x)) != 0)
                                ds.FillRectangle(left + x, 11 + y, 1, 1, Colors.White);
                left += width;
            }
        }

        return target.GetPixelColors();
    }

    internal static HaloPixels Lettering(string text)
    {
        var dots = RenderText(new(text, Protocol.Layout.Center));
        var result = new HaloPixels();
        for (int i = 0; i < dots.Length; i++) result[i % Width, i / Width] = dots[i].A >= 128;
        return result;
    }

    public static void Draw(WriteableBitmap bitmap, HaloScreenFrame frame, HaloPixels? previous = null, HaloPixels? next = null)
    {
        // 位图直接逐点显示，不经字形栅格化或 GPU 回读。
        var dots = frame.Pixels == null ? RenderText(frame) : null;
        uint edgeColor = 0xff32648b, normal = 0xff60bcfa, center = 0xffacf0ff;
        if (frame.Tint is { } color)
        {
            uint Color(double strength)
            {
                uint Scale(byte value) => (uint)Math.Clamp(Math.Round(value * strength), 0, 255);
                return 0xff000000u | Scale(color.R) << 16 | Scale(color.G) << 8 | Scale(color.B);
            }
            edgeColor = Color(0.55); normal = Color(1); center = Color(1.25);
        }
        using var pixels = bitmap.PixelBuffer.AsStream();
        Span<uint> row = stackalloc uint[Width * 4];
        for (var y = 0; y < Height * 4; y++)
        {
            var edge = y % 4 is 0 or 3;
            for (var x = 0; x < Width; x++)
            {
                var lit = frame.Pixels is { } map ? map[x, y / 4] : dots![y / 4 * Width + x].A >= 128;
                row[4 * x] = row[4 * x + 3] = lit ? (edge ? edgeColor : normal) : 0xff080f19;
                row[4 * x + 1] = row[4 * x + 2] = lit
                    ? (edge ? normal : center)
                    : (edge ? 0xff080f19 : previous?[x, y / 4] == true ? 0xffbf734c :
                       next?[x, y / 4] == true ? 0xff457fbb : 0xff142435);
            }
            pixels.Write(MemoryMarshal.AsBytes(row));
        }
        bitmap.Invalidate();
    }
}
