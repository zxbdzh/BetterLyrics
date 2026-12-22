using BetterLyrics.Core.Models.Domain;
using System;
using System.Globalization;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 电脑端的 256 × 32 点阵钟面，不对应固件场景编号。
internal static class HaloPixelClock
{
    // 按实拍校准数字的笔画和留白。其余字符用本机字体栅格化，不依赖设备或随包字体。
    internal static ReadOnlySpan<byte> Glyph(int value) => value switch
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

    public static HaloScreenFrame Draw(DateTime local, int face, bool night)
    {
        var map = new HaloPixels();
        var time = local.ToString("HH':'mm':'ss", CultureInfo.InvariantCulture);
        var date = local.ToString("MM'/'dd", CultureInfo.InvariantCulture);
        void Print(string text, int x, int y, int scale)
        {
            foreach (char ch in text)
            {
                var glyph = Glyph(ch);
                for (int row = 0; row < glyph.Length; row++)
                    for (int column = 0; column < 8; column++)
                        if ((glyph[row] & (0x80 >> column)) != 0)
                            for (int i = 0; i < scale; i++)
                                for (int j = 0; j < scale; j++)
                                    map[x + column * scale + i, y + row * scale + j] = true;
                x += 8 * scale;
            }
        }

        AppColor tint;
        string label;
        switch (face)
        {
            case 0:
                Print(time, 10, 6, 2);
                Print(date, 159, 9, 2);
                for (int x = 152; x < 244; x++) map[x, 4] = map[x, 30] = true;
                for (int y = 5; y < 30; y++) map[151, y] = map[244, y] = true;
                for (int i = 0; i < 4; i++)
                    for (int y = 1; y < 7; y++) map[167 + i * 20, y] = map[168 + i * 20, y] = true;
                tint = new(255, 108, 213, 246);
                label = $"{time}  {date}";
                break;
            case 1:
                Print(time[..5], 69, 1, 3);
                Print(time[6..], 208, 9, 2);
                // 以 12 点为起点，时针随分钟移动，秒针单独走时。
                void Hand(double turns, int start, int end)
                {
                    double angle = turns * Math.Tau;
                    for (int i = start * 2; i <= end * 2; i++)
                        map[35 + (int)Math.Round(i * Math.Sin(angle) / 2), 15 - (int)Math.Round(i * Math.Cos(angle) / 2)] = true;
                }
                for (int i = 0; i < 12; i++) Hand(i / 12d, i % 3 == 0 ? 12 : 14, 14);
                Hand((local.Hour + local.Minute / 60d) / 12, 0, 6);
                Hand(local.Minute / 60d, 0, 10);
                Hand(local.Second / 60d, 0, 12);
                tint = new(255, 255, 183, 86);
                label = time;
                break;
            default:
                Print(time[..5], 89, 6, 2);
                Landscape(map, night);
                tint = night ? new(255, 169, 151, 255) : new(255, 105, 236, 183);
                label = time[..5] + (night ? " 夜间" : " 白天");
                break;
        }
        return new(label, Protocol.Layout.Center) { Pixels = map, Tint = tint };
    }

    private static void Landscape(HaloPixels map, bool night)
    {
        // 中段为读时留白，两侧是高低不同的山脊与松树。
        ReadOnlySpan<(int X, int Y)> ridge = [(0, 25), (17, 12), (29, 22), (39, 17), (55, 29), (76, 29),
            (180, 29), (196, 29), (211, 16), (216, 20), (233, 7), (255, 26)];
        for (int i = 1; i < ridge.Length; i++)
        {
            var (x, y) = ridge[i - 1];
            var (right, end) = ridge[i];
            for (int k = x; k <= right; k++)
                if (k <= 76 || k >= 180) map[k, y + (end - y) * (k - x) / (right - x)] = true;
        }
        foreach (int tree in (ReadOnlySpan<int>)[59, 69, 186, 196])
        {
            int h = tree is 69 or 186 ? 10 : 15;
            for (int y = 0; y < h; y++)
            {
                int r = y >= h - 2 ? 0 : y / 4 + y % 4 / 2;
                for (int x = -r; x <= r; x++) map[tree + x, 29 - h + y] = true;
            }
        }
        for (int x = -6; x <= 6; x++)
            for (int y = -6; y <= 6; y++)
                if (x * x + y * y <= 36 && (!night || (x - 4) * (x - 4) + (y + 2) * (y + 2) > 34))
                    map[31 + x, 8 + y] = true;
        if (night)
            foreach (int x in (ReadOnlySpan<int>)[6, 52, 74, 182, 207, 248])
            {
                int y = 3 + x % 7;
                map[x, y] = map[x - 1, y] = map[x + 1, y] = map[x, y - 1] = map[x, y + 1] = true;
            }
    }
}
