using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    private HaloPixels[] _frames = [];
    private HaloSpectrum? _spectrum;
    private HaloPixelArt? _art;
    private sealed record AnimationStep(HaloPixelArt Art, int Index, string? Name, int Interval, int Threshold, bool Invert);
    private readonly List<AnimationStep> _undo = [];
    private int _animationDelay = 100;
    [ObservableProperty] public partial bool CanUndoFrames { get; set; }
    [ObservableProperty] public partial bool CanAddFrames { get; set; }
    [ObservableProperty] public partial bool CanRemoveFrame { get; set; }
    [ObservableProperty] public partial bool CanMoveEarlier { get; set; }
    [ObservableProperty] public partial bool CanMoveLater { get; set; }
    private long _frameAt;
    private int _index;
    private int _generation;
    private string? _audioName, _imageName;
    private bool _dirty;
    [ObservableProperty] public partial bool IsPixelPreview { get; set; }
    [ObservableProperty] public partial bool IsSpectrum { get; set; }
    [ObservableProperty] public partial bool IsAnimation { get; set; }
    [ObservableProperty] public partial bool IsPet { get; set; }
    [ObservableProperty] public partial bool Sleeping { get; set; }
    [ObservableProperty] public partial int SpectrumStyle { get; set; }
    [ObservableProperty] public partial int BarCountIndex { get; set; } = 1;
    [ObservableProperty] public partial int SpectrumGain { get; set; }
    [ObservableProperty] public partial int Threshold { get; set; } = 128;
    [ObservableProperty] public partial bool InvertArt { get; set; }
    [ObservableProperty] public partial int FrameInterval { get; set; } = 100;
    [ObservableProperty] public partial string FrameNumber { get; set; } = "";
    [ObservableProperty] public partial string FrameAction { get; set; } = "暂停";
    [ObservableProperty] public partial string FileHint { get; set; } = "";
    [ObservableProperty] public partial bool HasFrames { get; set; }
    private bool _pausedFrames;
    private string PixelHint => IsSpectrum ? _audioName ?? "合成样本 · 可选本机 WAV 前 2 秒，不播放声音"
        : IsPet ? "像素猫 · 可导出短动画"
        : _imageName ?? "导入 PNG、GIF 或 .wire 点阵文件，最多取前 20 帧";

    private void SelectPixels(HaloPreviewScene scene)
    {
        if (IsAnimation) _animationDelay = FrameInterval;
        _generation++;
        OpenArtCommand.Cancel();
        IsPet = scene == HaloPreviewScene.Pet;
        IsAnimation = scene == HaloPreviewScene.Animation;
        IsSpectrum = scene == HaloPreviewScene.Spectrum;
        IsPixelPreview = IsPet || IsAnimation || IsSpectrum;
        _frames = [];
        _dirty = IsPixelPreview;
        _pausedFrames = false;
        FrameAction = "暂停";
        FrameInterval = IsAnimation ? _animationDelay : 100;
        FileHint = "";
        _index = 0;
        if (IsSpectrum && _spectrum == null) _ = PrepareSpectrumAsync(_generation);
    }

    private async Task PrepareSpectrumAsync(int generation)
    {
        try
        {
            var sample = await Task.Run(() => HaloSpectrum.Example(CancellationToken.None));
            if (_generation != generation || _spectrum != null) return;
            _spectrum = sample;
            _dirty = true;
        }
        catch (Exception) { if (generation == _generation) FileHint = "无法生成频谱样本"; }
    }

    partial void OnThresholdChanged(int value) => _dirty = true;
    partial void OnInvertArtChanged(bool value) => _dirty = true;
    partial void OnSleepingChanged(bool value) => _dirty = true;
    partial void OnSpectrumStyleChanged(int value) => _dirty = true;
    partial void OnSpectrumGainChanged(int value) => _dirty = true;
    partial void OnBarCountIndexChanged(int value) => _dirty = true;

    private void DrawPixels(long now)
    {
        if (_dirty)
        {
            _dirty = false;
            _frames = IsPet ? HaloPixelArt.Cat(Sleeping)
                : IsSpectrum ? _spectrum?.Draw(Math.Clamp(SpectrumStyle, 0, 2),
                    16 << Math.Clamp(BarCountIndex, 0, 2), SpectrumGain) ?? []
                : _art?.Convert(Threshold, InvertArt) ?? [];
            _index = Math.Clamp(_index, 0, Math.Max(0, _frames.Length - 1));
            HasFrames = _frames.Length > 0;
            CanAddFrames = IsAnimation && HasFrames && _frames.Length < HaloPixels.Limit;
            CanRemoveFrame = IsAnimation && _frames.Length > 1;
            CanUndoFrames = IsAnimation && _undo.Count > 0;
            _frameAt = now;
        }
        if (!HasFrames)
        {
            FrameNumber = "";
            PreviewFrame = new(IsAnimation ? "选择图片或动图" : "正在准备", Protocol.Layout.Center);
            return;
        }
        int delay = Math.Clamp(FrameInterval, 50, 1000);
        if (!_pausedFrames && now - _frameAt >= delay)
        {
            var steps = (now - _frameAt) / delay;
            _index = (int)((_index + steps) % _frames.Length);
            _frameAt += steps * delay;
        }
        if (PreviewFrame.Pixels == _frames[_index]) return;
        CanMoveEarlier = IsAnimation && _index > 0;
        CanMoveLater = IsAnimation && _index + 1 < _frames.Length;
        FrameNumber = $"{_index + 1} / {_frames.Length} 帧";
        PreviewFrame = new((IsPet ? "像素猫 " : IsSpectrum ? "频谱 " : "动画 ") + FrameNumber, Protocol.Layout.Center)
            { Pixels = _frames[_index] };
    }

    [RelayCommand]
    private void PlayFrame(string action)
    {
        if (!IsPixelPreview || !HasFrames) return;
        _pausedFrames = action != "Toggle" || !_pausedFrames;
        FrameAction = _pausedFrames ? "播放" : "暂停";
        if (action == "Next") _index = (_index + 1) % _frames.Length;
        if (action == "Back") _index = (_index + _frames.Length - 1) % _frames.Length;
        DrawPixels(_frameAt = Environment.TickCount64);
    }

    [RelayCommand]
    private void EditFrame(string action)
    {
        if (!IsAnimation || _art == null || OpenArtCommand.IsRunning) return;
        if (action == "Undo" && _undo.Count > 0)
        {
            var step = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            _art = step.Art;
            _index = step.Index;
            _imageName = step.Name;
            FrameInterval = step.Interval;
            Threshold = step.Threshold;
            InvertArt = step.Invert;
            ShowEditedFrame();
        }
        else if (Enum.TryParse<HaloFrameEdit>(action, out var edit))
            ApplyEdit(edit);
    }

    private void RememberAnimation()
    {
        if (_art == null) return;
        if (_undo.Count == HaloPixels.Limit) _undo.RemoveAt(0);
        _undo.Add(new(_art, _index, _imageName, FrameInterval, Threshold, InvertArt));
    }

    private void ApplyEdit(HaloFrameEdit edit, HaloPixelArt? addition = null)
    {
        if (_art == null) return;
        if (_art.Edit(edit, _index, out var selected, addition) is not { } changed)
        {
            FileHint = edit switch
            {
                HaloFrameEdit.Append or HaloFrameEdit.Duplicate => $"最多 20 帧，还可添加 {HaloPixels.Limit - _art.Count} 帧。",
                HaloFrameEdit.Remove => "至少保留一帧。",
                HaloFrameEdit.Back => "已经是第一帧。",
                _ => "已经是最后一帧。"
            };
            return;
        }
        RememberAnimation();
        _art = changed;
        _index = selected;
        _imageName = "正在编辑 · 导出后可在本机保留，原文件不变";
        ShowEditedFrame();
    }

    private void ShowEditedFrame()
    {
        FileHint = "";
        _pausedFrames = true;
        FrameAction = "播放";
        _dirty = true;
        RefreshClockPreview();
    }

    [RelayCommand]
    private async Task OpenArtAsync(string? mode, CancellationToken token)
    {
        if (!IsAnimation && !IsSpectrum) return;
        var generation = _generation;
        var wave = IsSpectrum;
        var append = mode == "Append";
        if (append && (!IsAnimation || _art == null || !CanAddFrames)) return;
        FileHint = "";
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            var (_, path) = await picker.PickSingleFileAsync(wave ? [".wav"] : [".png", ".gif", ".wire"], WindowType.SettingsWindow);
            if (path == null || generation != _generation || token.IsCancellationRequested) return;
            FileHint = "正在读取…";
            HaloSpectrum? audio = null;
            HaloPixelArt? image = null;
            await Task.Run(() =>
            {
                using var file = File.OpenRead(path);
                if (wave) audio = HaloSpectrum.FromWave(file, token);
                else image = HaloPixelArt.Load(file, Path.GetExtension(path).Equals(".wire", StringComparison.OrdinalIgnoreCase), token);
            }, token);
            if (generation != _generation || token.IsCancellationRequested) return;
            if (wave)
            {
                _spectrum = audio;
                _audioName = Path.GetFileName(path) + " · 前 2 秒";
            }
            else
            {
                if (append)
                {
                    ApplyEdit(HaloFrameEdit.Append, image);
                    return;
                }
                RememberAnimation();
                _art = image!;
                _imageName = Path.GetFileName(path) + " · 最多 20 帧，统一帧间隔";
                FrameInterval = Math.Clamp(_art.Delay, 50, 1000);
                InvertArt = false;
                Threshold = 128;
            }
            _dirty = true;
            _index = 0;
            FileHint = "";
            RefreshClockPreview();
        }
        catch (Exception)
        {
            if (generation == _generation) FileHint = wave ? "无法读取，请选用单声道或双声道 PCM WAV。"
                : "无法读取。请选择不超过 12 MB 的 PNG、GIF 或兼容的 .wire 文件。";
        }
    }

    [RelayCommand]
    private async Task ExportArtAsync(string type)
    {
        if (!IsPixelPreview || !HasFrames) return;
        var generation = _generation;
        bool gif = type == "gif";
        DrawPixels(Environment.TickCount64);
        var frames = _frames;
        if (frames.Length == 0) return;
        var exporting = _art;
        var category = IsAnimation ? _art?.Category ?? (byte)2 : IsPet ? (byte)4 : (byte)2;
        var delay = Math.Clamp(FrameInterval, 50, 1000);
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            var (_, path) = await picker.PickSaveFileAsync(
                new System.Collections.Generic.Dictionary<string, System.Collections.Generic.IList<string>>
                    { [gif ? "GIF 动图" : "PixelBar 点阵"] = [gif ? ".gif" : ".wire"] },
                "Halo", WindowType.SettingsWindow);
            if (path == null || generation != _generation) return;
            var data = await Task.Run(() => gif ? HaloPixelArt.Gif(frames, delay) : HaloPixels.Encode(frames, delay, category));
            await File.WriteAllBytesAsync(path, data);
            if (generation == _generation && _art == exporting) FileHint = $"已导出 {frames.Length} 帧到本机。";
        }
        catch (Exception) { if (generation == _generation) FileHint = "文件保存失败，请检查目标目录。"; }
    }
}
