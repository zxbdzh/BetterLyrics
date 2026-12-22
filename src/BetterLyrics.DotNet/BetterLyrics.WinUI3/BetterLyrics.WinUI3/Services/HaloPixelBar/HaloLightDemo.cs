using BetterLyrics.Core.Models.Settings;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Domain;
using System;
using System.Collections.Generic;
using System.Threading;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 只在用户打开演示时合成四秒节奏。预计算的只是灯帧，没有取音、播放或设备操作。
internal sealed class HaloLightDemo
{
    private const int Rate = 44100;
    private const int LoopMs = 4000;
    private readonly List<(long Sample, HaloLightFrame Frame)> _changes = [];

    public HaloLightDemo(AppColor accent, CancellationToken token, bool smooth = false, HaloRhythmSettings? rhythm = null)
    {
        token.ThrowIfCancellationRequested();
        var light = new HaloMusicLight(Rate, smooth, rhythm);
        light.TrySetAlbumColors(light.Reset(), [accent]);
        _changes.Add((0, light.AlbumBase));
        var stereo = new float[2 * Rate / 10];
        void Remember(long at, HaloLightFrame frame) => _changes.Add((at, frame));
        for (var start = 0; start < Rate * LoopMs / 1000; start += stereo.Length / 2)
        {
            token.ThrowIfCancellationRequested();
            for (var i = 0; i < stereo.Length / 2; i++)
            {
                // 120 BPM，先留出分析器的预热时间。复用回归样本的下扫底鼓，交替加入中、高频泛音。
                var offset = start + i - Rate / 4;
                var t = (offset % (Rate / 2)) / (double)Rate;
                var value = 0f;
                if (t >= 0 && t < 0.2)
                {
                    var phase = 50 * t + 2.5 * (1 - Math.Exp(-t / 0.025));
                    var tone = (offset / (Rate / 2)) % 2 == 0 ? 880 : 6000;
                    value = (float)((0.5 * Math.Sin(Math.Tau * phase) + 0.09 * Math.Sin(Math.Tau * tone * t))
                        * Math.Exp(-t / 0.06));
                }
                stereo[2 * i] = stereo[2 * i + 1] = value;
            }
            light.Process(stereo, Remember);
        }
    }

    // 按歌词演示的位置直接取值。拖动、循环或 UI 卡顿后只画当前帧，不回放错过的闪动。
    public HaloLightFrame At(int positionMs)
    {
        var sample = Math.Max(0, positionMs) % LoopMs * Rate / 1000;
        for (var i = _changes.Count - 1; i > 0; i--)
            if (_changes[i].Sample <= sample) return _changes[i].Frame;
        return _changes[0].Frame;
    }
}
