using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    private static readonly int[] Tempos = [90, 120, 128, 130, 132, 140, 150, 160];
    private HaloLightLab.Run? _pulseRun, _smoothRun;
    private HaloLightLab.Run? CurrentRun => LabMode == 1 ? _smoothRun : _pulseRun;
    private long _labStart;
    private bool _labSeeking;
    private int _lastColumn = -1;
    private CancellationTokenSource? _comparison;
    [ObservableProperty] public partial bool IsLab { get; set; }
    [ObservableProperty] public partial bool LabReady { get; set; }
    [ObservableProperty] public partial int LabSource { get; set; } = 5;
    [ObservableProperty] public partial int LabDelay { get; set; }
    [ObservableProperty] public partial int LabFault { get; set; }
    [ObservableProperty] public partial int LabMode { get; set; }
    [ObservableProperty] public partial int LabPreset { get; set; }
    [ObservableProperty] public partial int LabLength { get; set; } = 1;
    [ObservableProperty] public partial int LabTime { get; set; }
    [ObservableProperty] public partial bool LabPaused { get; set; }
    [ObservableProperty] public partial string LabPosition { get; set; } = "";
    [ObservableProperty] public partial string LabStats { get; set; } = "";
    [ObservableProperty] public partial string LabResult { get; set; } = "";
    [ObservableProperty] public partial string LabHint { get; set; } = "";
    [ObservableProperty] public partial string LabSaved { get; set; } = "";
    [ObservableProperty] public partial AppColor LabDesired { get; set; }
    [ObservableProperty] public partial AppColor LabActual { get; set; }
    public string LabSourceName => LabSource != Tempos.Length ? "合成 16 拍 · 只对比颜色，不播放音频" :
        _clip == null ? "请先在「自定义频谱」选择 WAV。" : $"已选 WAV · 从 {_clip.OffsetMs / 1000d:0.###} 秒起的 2 秒" + (_voice == null ? "" : " · 含独立人声轨");

    partial void OnLabSourceChanged(int value) { OnPropertyChanged(nameof(LabSourceName)); ResetLab(); }
    partial void OnLabDelayChanged(int value) => ResetLab();
    partial void OnLabFaultChanged(int value) => ResetLab();
    partial void OnLabPresetChanged(int value)
    {
        ResetLab();
        LabMode = value is 1 or 2 ? 1 : 0;
    }
    partial void OnLabModeChanged(int value)
    {
        _lastColumn = -1;
        LabSaved = "";
        DescribeRun();
    }
    partial void OnLabPausedChanged(bool value) => _labStart = Environment.TickCount64 - LabTime;
    partial void OnLabTimeChanged(int value)
    {
        if (!_labSeeking) _labStart = Environment.TickCount64 - value;
    }
    partial void OnIsLabChanged(bool value)
    {
        ResetLab();
        OnPropertyChanged(nameof(LabSourceName));
    }

    [RelayCommand]
    private void UseWaveForLights()
    {
        if (_clip == null) return;
        LabSource = Tempos.Length;
        PreviewPeriod = (int)HaloPreviewScene.LightLab;
    }

    private void ResetLab()
    {
        _comparison?.Cancel();
        _comparison = null;
        _pulseRun = _smoothRun = null;
        _lastColumn = -1;
        LabReady = false;
        BandSummary = LabSaved = LabStats = LabResult = LabHint = "";
        LabDesired = LabActual = default;
    }

    private HaloRhythmSettings SelectedStyle => LabPreset switch
    {
        1 => Rhythm with { Style = 0, Response = 1, Sensitivity = -8 },
        2 => Rhythm with { Style = 1, Response = 2, Sensitivity = 0, UseAccent = false },
        3 => Rhythm with { Style = 2, Response = 0, Sensitivity = 4 },
        _ => Rhythm
    };

    [RelayCommand]
    private void SaveLabStyle()
    {
        if (!IsLab || !LabReady) return;
        // 只存配色风格、响应和模式；不存片段、模拟故障、设备亮度或控制权。
        var style = SelectedStyle;
        MusicLightMode = LabMode == 1 ? 0 : 1;
        ApplyRhythm(style);
        LabSaved = "已保存，下次手动开始跟随时使用。";
    }

    [RelayCommand]
    private async Task CompareLightsAsync()
    {
        if (!IsLab || _statusTimer == null) return;
        ResetLab();
        int index = LabSource;
        var clip = _clip;
        var voice = index == Tempos.Length ? _voice : null;
        if ((uint)index > Tempos.Length || index == Tempos.Length && clip == null)
        {
            LabHint = "没有可对比的片段";
            return;
        }
        int latency = LabDelay switch { 1 => 60, 2 => 61, _ => 0 };
        bool jitter = LabDelay == 3;
        var fault = (HaloLightFault)LabFault;
        var style = PreviewRhythm(SelectedStyle);
        var accent = DemoAccent;
        using var request = new CancellationTokenSource();
        var token = request.Token;
        _comparison = request;
        LabHint = "正在分析同一段音频…";
        try
        {
            var runs = await Task.Run(() =>
            {
                var audio = index == Tempos.Length ? clip! : HaloLightLab.Example(Tempos[index]);
                var lab = new HaloLightLab(audio, accent, style, token, voice);
                token.ThrowIfCancellationRequested();
                return (new HaloLightLab.Run(lab, false, latency, jitter, fault), new HaloLightLab.Run(lab, true, latency, jitter, fault));
            }, token);
            if (token.IsCancellationRequested) return;
            (_pulseRun, _smoothRun) = runs;
            LabLength = _pulseRun.Duration;
            LabTime = 0;
            LabPaused = false;
            _labStart = Environment.TickCount64;
            LabHint = "";
            LabReady = true;
            DescribeRun();
            DrawLab(_labStart);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) LabHint = "片段分析失败，请更换样本。"; }
        finally { if (ReferenceEquals(_comparison, request)) _comparison = null; }
    }

    private void DescribeRun()
    {
        if (CurrentRun is not { } run) return;
        string rate = run.Detected == 0 ? "未检测到重拍" : $"检测 {run.Detected} 拍 · 提亮 {run.Verified} 次 · 跳过 {1d - (double)run.Verified / run.Detected:P0}";
        LabStats = run.Smooth ? $"平滑起伏 · 确认更新 {run.Verified} 次 · 过期 {run.Expired} 次（不含初始底色）"
            : $"{rate}\n生成限速 {run.GenerationSkips} · 发送限速 {run.Spacing} · 过期 {run.Expired} · 其他未送达 {run.Unconfirmed}";
        LabResult = run.Finish switch
        {
            HaloLightFinish.Restored => $"模拟结束 · {run.Writes} 次写入（含恢复 {run.RestoreWrites} 次），原 44 字节一致",
            HaloLightFinish.Lost => "模拟断连 · 旧连接已失效，不向新连接恢复",
            HaloLightFinish.Ignored => "模拟写入未生效 · 两次回读仍是原值，不重发",
            HaloLightFinish.NotConfirmed => "模拟恢复未确认 · 已停止，请重新读取状态",
            _ => "模拟手动关灯或改灯 · 已让出，未写入恢复指令"
        };
        LabHint = LabFault == (int)HaloLightFault.StaleOnce ? "首次回读是旧值，第二次确认成功，未重发。"
            : run.Finish == HaloLightFinish.Restored && run.Expired > 0 ? "超过 60 ms 有效期，丢弃过期帧，不补闪。"
            : !run.Smooth && run.GenerationSkips + run.Spacing > 0 && run.Finish == HaloLightFinish.Restored
                ? "两次提亮至少间隔 460 ms。试试在同一位置切换到平滑起伏。" : "";
    }

    [RelayCommand]
    private void InspectVirtualLight()
    {
        if (IsLab && CurrentRun is { } run) LabHint = run.Inspect();
    }

    [ObservableProperty] public partial bool ShowBands { get; set; }
    [ObservableProperty] public partial string BandSummary { get; set; } = "";
    partial void OnShowBandsChanged(bool value) => _lastColumn = -1;

    private void DrawLab(long now)
    {
        if (CurrentRun is not { } run)
        {
            PreviewFrame = new("节奏对照", Protocol.Layout.Center);
            return;
        }
        _labSeeking = true;
        try { if (!LabPaused) LabTime = (int)(Math.Max(0, now - _labStart) % run.Duration); }
        finally { _labSeeking = false; }
        (LabDesired, LabActual) = run.Colors(LabTime);
        var (low, mid, high) = run.Bands(LabTime);
        var level = run.LevelDb(LabTime) is { } db ? $"{db:0.0} dBFS" : "静音";
        var vocal = !run.HasVoice ? "" : run.VoiceDb(LabTime) is double v ? $" · 人声 {v:0.0} dBFS" : " · 人声静音";
        BandSummary = $"强度 {level} · 低 {low:P0} · 中 {mid:P0} · 高 {high:P0}" + vocal;
        int column = 255 * LabTime / run.Duration;
        if (column == _lastColumn) return;
        _lastColumn = column;
        LabPosition = $"{LabTime / 1000d:0.00} / {run.Duration / 1000d:0.00} 秒";
        if (ShowBands)
        {
            PreviewFrame = new(run.HasVoice ? "低、中、高频能量与人声强度" : "低、中、高频能量占比", Protocol.Layout.Center) { Pixels = run.BandGraph(LabTime) };
            return;
        }
        PreviewFrame = new("上轨：平滑亮度和检测点；下轨：模拟回读", Protocol.Layout.Center) { Pixels = run.Timeline(LabTime) };
    }
}
