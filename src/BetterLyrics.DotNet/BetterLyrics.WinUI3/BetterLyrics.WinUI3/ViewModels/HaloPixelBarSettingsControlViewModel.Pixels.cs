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
    private sealed record AnimationStep(HaloPixelArt Art, int Index, string? Name, int Interval, int Threshold, bool Invert, SceneDraft Scene);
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
    private string PixelHint => IsSpectrum ? _audioName ?? "合成样本 · 可选本机 WAV 任意 2 秒，不播放声音"
        : IsPet ? "像素猫 · 可导出短动画"
        : _imageName ?? "打开 PNG、GIF、.wire 或 .haloart 工程 · 最多输出 20 帧";

    private void SelectPixels(HaloPreviewScene scene)
    {
        if (IsAnimation) _animationDelay = FrameInterval;
        _stroke = null;
        _confirm = null;
        _generation++;
        InvalidateCheck();
        OpenArtCommand.Cancel();
        ClearImport();
        IsPet = scene == HaloPreviewScene.Pet;
        IsAnimation = scene == HaloPreviewScene.Animation;
        IsSpectrum = scene == HaloPreviewScene.Spectrum;
        OnPropertyChanged(nameof(CanSeekWave));
        IsPixelPreview = IsPet || IsAnimation || IsSpectrum;
        _frames = [];
        _dirty = IsPixelPreview;
        _pausedFrames = false;
        FrameAction = "暂停";
        FrameInterval = IsAnimation ? _animationDelay : 100;
        FileHint = "";
        _index = 0;
        if (IsSpectrum || scene == HaloPreviewScene.Lyrics && GapArt == 3) PrepareGapSpectrum();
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

    partial void OnThresholdChanged(int value) { InvalidateCheck(); _dirty = true; }
    partial void OnInvertArtChanged(bool value) { InvalidateCheck(); _dirty = true; }
    partial void OnFrameIntervalChanged(int value) => InvalidateCheck();
    partial void OnSleepingChanged(bool value) => _dirty = true;
    partial void OnSpectrumStyleChanged(int value) => _dirty = true;
    partial void OnSpectrumGainChanged(int value) => _dirty = true;
    partial void OnBarCountIndexChanged(int value) => _dirty = true;

    private void DrawPixels(long now)
    {
        if (PendingImport)
        {
            if (_clipFrames.Length > 0)
            {
                var frame = (int)((now - _clipAt) / Math.Max(1, _selection!.Delay) % _clipFrames.Length);
                PreviewFrame = new($"选段 {frame + 1}/{_clipFrames.Length}", Protocol.Layout.Center) { Pixels = _clipFrames[frame] };
            }
            else PreviewFrame = new("请调整选段", Protocol.Layout.Center);
            return;
        }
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
        if (!IsPixelPreview || !HasFrames || PendingImport) return;
        _pausedFrames = action != "Toggle" || !_pausedFrames;
        FrameAction = _pausedFrames ? "播放" : "暂停";
        if (action == "Next") _index = (_index + 1) % _frames.Length;
        if (action == "Back") _index = (_index + _frames.Length - 1) % _frames.Length;
        DrawPixels(_frameAt = Environment.TickCount64);
    }

    [RelayCommand]
    private void EditFrame(string action)
    {
        if (!IsAnimation || _art == null || OpenArtCommand.IsRunning || PendingImport) return;
        if (action == "Undo" && _undo.Count > 0)
        {
            var step = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            _art = step.Art;
            RestoreScene(step.Scene);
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
        InvalidateCheck();
        if (_art == null) return;
        if (_undo.Count == HaloPixels.Limit) _undo.RemoveAt(0);
        _undo.Add(new(_art, _index, _imageName, FrameInterval, Threshold, InvertArt, CaptureScene()));
        _sceneSource = null;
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

    private HaloWave? _voice;
    [ObservableProperty] public partial string VoiceHint { get; set; } = "";
    private void ClearVoice()
    {
        _voice = null;
        VoiceHint = "";
    }

    private HaloWave? _clip;
    private string? _wavePath;
    public bool CanSeekWave => IsSpectrum && _wavePath != null;
    [ObservableProperty] public partial int WaveOffset { get; set; }
    [ObservableProperty] public partial int WaveMax { get; set; } = 1;
    public string WaveTime => $"{WaveOffset / 1000d:0.###} 秒起 · 取 2 秒，不足补静音";
    partial void OnWaveOffsetChanged(int value) => OnPropertyChanged(nameof(WaveTime));
    [ObservableProperty] public partial bool Nearest { get; set; }
    [ObservableProperty] public partial bool PendingImport { get; set; }
    [ObservableProperty] public partial int Sampling { get; set; } = 1;
    [ObservableProperty] public partial int CutStart { get; set; }
    [ObservableProperty] public partial int CutEnd { get; set; } = 100;
    [ObservableProperty] public partial int CutLimit { get; set; } = 100;
    [ObservableProperty] public partial string ImportSummary { get; set; } = "";
    [ObservableProperty] public partial bool CanConfirm { get; set; }
    public bool EditPixels => !PendingImport;
    partial void OnPendingImportChanged(bool value) => OnPropertyChanged(nameof(EditPixels));
    private HaloPixelArt? _sourceArt, _selection;
    private HaloPixels[] _clipFrames = [];
    private long _clipAt;
    private bool _append;
    private int _appendInterval;
    private string _pendingName = "";
    public bool CustomCut => Sampling == 2;
    partial void OnSamplingChanged(int value) { OnPropertyChanged(nameof(CustomCut)); SampleImport(); }
    partial void OnCutStartChanged(int value) => SampleImport();
    partial void OnCutEndChanged(int value) => SampleImport();

    private void ClearImport()
    {
        _sourceArt = _selection = null;
        _clipFrames = [];
        _pendingName = "";
        PendingImport = CanConfirm = false;
    }

    private void SampleImport()
    {
        if (_sourceArt == null) return;
        var available = HaloPixels.Limit - (_append ? _art!.Count : 0);
        var start = CustomCut ? CutStart : 0;
        var end = CustomCut ? CutEnd : _sourceArt.Duration;
        bool head = Sampling == 0;
        CanConfirm = false;
        _selection = null;
        _clipFrames = [];
        if (_sourceArt.HeadOnly && !head) { ImportSummary = "超出解码预算，只可选择保留开头。"; return; }
        if (start < 0 || end <= start || end > _sourceArt.Duration || available < 1)
        {
            ImportSummary = $"请选择 0–{_sourceArt.Duration} 毫秒内的有效片段。";
            return;
        }
        _selection = _sourceArt.SelectFrames(head, start, end, available, _append ? _appendInterval : null);
        _clipFrames = _selection.Convert(_append ? Threshold : 128, _append && InvertArt);
        _clipAt = Environment.TickCount64;
        var time = _selection.Count * _selection.Delay;
        ImportSummary = (_sourceArt.HeadOnly ? "超过解码预算 · 只读开头 " : "源 ") +
            $"{_sourceArt.Count} 帧 / {_sourceArt.Duration} ms → {_selection.Count} 帧 × {_selection.Delay} ms = {time} ms · 剩余容量 {available} 帧" +
            (CustomCut ? $" · 选段 {start}–{end} ms" : "") +
            (time == end - start ? "" : head ? " · 仅保留开头并统一间隔" : " · 时长会改变") +
            (_sourceArt.UsedFallback ? " · 零间隔按 100 ms" : "") + (_append ? " · 将追加" : " · 将替换");
        CanConfirm = true;
    }

    [RelayCommand]
    private void FinishImport(string action)
    {
        if (!PendingImport) return;
        var selected = _selection;
        var name = _pendingName;
        ClearImport();
        if (action == "Confirm" && selected != null)
        {
            if (_append) { ApplyEdit(HaloFrameEdit.Append, selected); return; }
            RememberAnimation();
            _art = selected;
            _imageName = name;
            FrameInterval = selected.Delay;
            Threshold = 128;
            InvertArt = false;
            _index = 0;
            _pausedFrames = false;
            FrameAction = "暂停";
        }
        _dirty = true;
        RefreshClockPreview();
    }

    [RelayCommand]
    private async Task OpenArtAsync(string? mode, CancellationToken token)
    {
        if (PendingImport || !IsAnimation && !IsSpectrum) return;
        var generation = _generation;
        var wave = IsSpectrum;
        bool voice = mode == "Voice";
        if (voice && (!wave || _clip == null)) return;
        if (mode == "RemoveVoice") { ClearVoice(); FileHint = ""; return; }
        var append = mode == "Append";
        var sheet = mode == "Sheet";
        int columns = SheetColumns, rows = SheetRows;
        if (append && (!IsAnimation || _art == null || !CanAddFrames)) return;
        FileHint = "";
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            var offset = voice ? _clip!.OffsetMs : wave && mode == "Seek" ? WaveOffset : 0;
            var path = wave && mode == "Seek" ? _wavePath : (await picker.PickSingleFileAsync(
                wave ? [".wav"] : sheet ? [".png"] : [".png", ".gif", ".wire", ".haloart"], WindowType.SettingsWindow)).path;
            if (path == null || generation != _generation || token.IsCancellationRequested) return;
            FileHint = "正在读取…";
            HaloSpectrum? audio = null;
            HaloWave? clip = null;
            HaloPixelArt? image = null;
            var nearest = Nearest;
            int threshold = 128;
            bool invert = false;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            await Task.Run(() =>
            {
                using var file = File.OpenRead(path);
                if (wave)
                {
                    clip = HaloWave.Read(file, offset, budget.Token);
                    if (!voice) audio = HaloSpectrum.FromClip(clip, budget.Token);
                }
                else if (sheet) image = HaloPixelArt.Sheet(file, columns, rows, budget.Token);
                else if (Path.GetExtension(path).Equals(".haloart", StringComparison.OrdinalIgnoreCase))
                    image = HaloPixelArt.OpenProject(file, out threshold, out invert);
                else image = HaloPixelArt.ReadSource(file, Path.GetExtension(path).Equals(".wire", StringComparison.OrdinalIgnoreCase), budget.Token, nearest);
                budget.Token.ThrowIfCancellationRequested();
            }, token);
            if (generation != _generation || token.IsCancellationRequested) return;
            if (voice)
            {
                if (clip!.LengthMs != _clip!.LengthMs)
                {
                    FileHint = "人声轨须与原曲等长。原选段和已有音轨未改变。";
                    return;
                }
                _voice = clip;
                VoiceHint = $"已附加人声轨 · 从 {clip.OffsetMs / 1000d:0.###} 秒起 · 重选原曲或选段后清除";
                FileHint = "";
                return;
            }
            if (wave)
            {
                ClearVoice();
                _spectrum = audio;
                _wavePath = path;
                _clip = clip!;
                WaveMax = Math.Max(1, clip!.LengthMs - 1);
                WaveOffset = offset;
                OnPropertyChanged(nameof(CanSeekWave));
                _audioName = $"{Path.GetFileName(path)} · {offset / 1000d:0.###} 秒起";
            }
            else
            {
                if (image!.NeedsSampling || image.Count > 1 && Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
                {
                    _append = append;
                    _appendInterval = Math.Clamp(FrameInterval, 50, 1000);
                    Sampling = image.NeedsSampling && !image.HeadOnly ? 1 : 0;
                    CutStart = 0;
                    CutLimit = CutEnd = image.Duration;
                    _sourceArt = image;
                    _pendingName = Path.GetFileName(path);
                    PendingImport = true;
                    FileHint = "";
                    SampleImport();
                    RefreshClockPreview();
                    return;
                }
                if (append)
                {
                    ApplyEdit(HaloFrameEdit.Append, image);
                    return;
                }
                RememberAnimation();
                _art = image!;
                _imageName = Path.GetFileName(path) + " · 最多 20 帧，统一帧间隔";
                FrameInterval = Math.Clamp(_art.Delay, 50, 1000);
                InvertArt = invert;
                Threshold = threshold;
            }
            _dirty = true;
            _index = 0;
            FileHint = "";
            RefreshClockPreview();
        }
        catch (Exception)
        {
            if (generation == _generation) FileHint = wave ? "无法读取，请选用单声道或双声道 PCM WAV。"
                : sheet ? "请选择能被行列数整除的静态 PNG，合计不超过 20 帧。"
                : "无法读取。请选择不超过 12 MB 的 PNG、GIF、.haloart 或兼容的 .wire 文件。";
        }
    }

    [RelayCommand]
    private async Task ExportArtAsync(string type)
    {
        if (!IsPixelPreview || !HasFrames || PendingImport) return;
        var generation = _generation;
        bool gif = type == "gif";
        bool project = type == "project";
        if (project && !IsAnimation) return;
        int threshold = Threshold;
        bool invert = InvertArt;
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
                    { [project ? "花再动画工程" : gif ? "GIF 动图" : "PixelBar 点阵"] = [project ? ".haloart" : gif ? ".gif" : ".wire"] },
                "Halo", WindowType.SettingsWindow);
            if (path == null || generation != _generation) return;
            var data = await Task.Run(() => project ? exporting!.Project(delay, threshold, invert)
                : gif ? HaloPixelArt.Gif(frames, delay) : HaloPixels.Encode(frames, delay, category));
            await HaloLocalFile.SaveAsync(path, data);
            if (generation == _generation && _art == exporting) FileHint = project ? "已另存可编辑工程。" : $"已导出 {frames.Length} 帧到本机。";
        }
        catch (Exception) { if (generation == _generation) FileHint = "文件保存失败，请检查目标目录。"; }
    }
}
