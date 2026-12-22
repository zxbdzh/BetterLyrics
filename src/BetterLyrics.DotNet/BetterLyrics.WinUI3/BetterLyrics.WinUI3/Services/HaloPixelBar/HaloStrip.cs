using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Domain;
using System;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 只供设置页绘制动画。位置是视图里的渐变采样点，绝不将其解释为 A106 的独立灯区。
internal static class HaloStrip
{
    public static AppColor[] Preview(HaloAmbientLightMode mode, AppColor tint, int level, double phase)
    {
        var colors = new AppColor[17];
        double brightness = (Math.Clamp(level, 0, 2) + 1) / 3d;
        var (hue, _, _) = ColorHelper.ToHsl(tint);
        phase -= Math.Floor(phase);
        for (var i = 0; i < colors.Length; i++)
        {
            double x = i / 16d;
            var color = tint;
            double strength = mode switch
            {
                HaloAmbientLightMode.Breathing => 0.56 - 0.44 * Math.Cos(Math.Tau * phase),
                HaloAmbientLightMode.ColorRipple => 0.64 + 0.36 * Math.Cos(Math.Tau * (phase - Math.Abs(x - 0.5))),
                HaloAmbientLightMode.FlowingTrail => 0.18 + 0.82 * Math.Pow(0.5 + 0.5 * Math.Cos(Math.Tau * (phase - x)), 3),
                HaloAmbientLightMode.DynamicLight => 0.35 + 0.65 * Math.Pow(Math.Sin(Math.Tau * phase), 4),
                HaloAmbientLightMode.Off => 0,
                _ => 1
            };
            if (mode is HaloAmbientLightMode.RainbowTide or HaloAmbientLightMode.ColorRipple)
            {
                var offset = mode == HaloAmbientLightMode.RainbowTide ? phase + x * 0.45 : phase - Math.Abs(x - 0.5);
                color = ColorHelper.FromHsl((hue + 360 * (offset + 1)) % 360, 0.84, 0.56);
            }
            byte Scale(byte channel) => (byte)Math.Round(channel * strength * brightness);
            colors[i] = new(255, Scale(color.R), Scale(color.G), Scale(color.B));
        }
        return colors;
    }

    public static AppColor[] Signal(int state, long elapsed)
    {
        var phase = elapsed / 3000d;
        return state switch
        {
            5 when elapsed % 60000 < 5000 => Preview(HaloAmbientLightMode.DynamicLight, new(255, 255, 162, 48), 2, phase / 2),
            4 => Preview(HaloAmbientLightMode.SolidColor, new(255, 240, 56, 66), 1, phase),
            3 => Preview(HaloAmbientLightMode.FlowingTrail, new(255, 54, 190, 236), 2, phase),
            2 => Preview(HaloAmbientLightMode.Breathing, new(255, 152, 125, 255), 2, phase),
            1 when elapsed < 5000 => Preview(HaloAmbientLightMode.ColorRipple, new(255, 80, 230, 170), 2, phase),
            _ => []
        };
    }
}
