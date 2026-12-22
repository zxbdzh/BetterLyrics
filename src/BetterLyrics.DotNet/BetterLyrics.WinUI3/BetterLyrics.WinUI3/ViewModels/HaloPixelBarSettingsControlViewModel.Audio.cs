using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    private object? _audioConnection;
    private string[] _paths = [];
    [ObservableProperty] public partial string[] Targets { get; set; } = [];
    [ObservableProperty] public partial int TargetIndex { get; set; } = -1;
    [ObservableProperty] public partial bool NeedsTarget { get; set; }
    [ObservableProperty] public partial string TargetStatus { get; set; } = "";

    private void RefreshTargets(bool connected)
    {
        if (!connected || !ReferenceEquals(_audioConnection, _haloPixelBarService.ConnectionId))
        {
            AudioInfo = AudioIdle;
            _audioConnection = null;
        }
        TargetStatus = _haloPixelBarService.TargetStatus;
        var paths = _haloPixelBarService.Targets;
        if (!_paths.SequenceEqual(paths))
        {
            _paths = paths;
            TargetIndex = -1;
            Targets = paths.Select((path, i) =>
            {
                var id = path.Split('#').ElementAtOrDefault(2) ?? path;
                return $"A106 · {i + 1} · {id[Math.Max(0, id.Length - 12)..]}";
            }).ToArray();
        }
        NeedsTarget = !connected && _paths.Length > 0;
    }

    [RelayCommand]
    private void ChooseTarget()
    {
        if ((uint)TargetIndex < _paths.Length) _haloPixelBarService.ChooseTarget(_paths[TargetIndex]);
        RefreshStatus();
    }

    private const string AudioIdle = "手动读取硬件音量和音效编号";
    [ObservableProperty] public partial string AudioInfo { get; set; } = AudioIdle;

    [RelayCommand]
    private async Task ReadAudioAsync()
    {
        if (!CanReadLight || _statusTimer == null || _lightRequest != null) return;
        using var request = new CancellationTokenSource();
        _lightRequest = request;
        AudioInfo = "正在读取…";
        RefreshStatus();
        try
        {
            _audioConnection = _haloPixelBarService.ConnectionId;
            var snapshot = await _haloPixelBarService.ReadAudioAsync(request.Token);
            if (!request.IsCancellationRequested && ReferenceEquals(_audioConnection, _haloPixelBarService.ConnectionId))
                AudioInfo = snapshot is { } state ? $"上次读取 {DateTime.Now:HH:mm:ss} · {state.Summary}"
                    : "未获得完整读数，请稍后再试。";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_lightRequest == request)
            {
                _lightRequest = null;
                RefreshStatus();
            }
        }
    }

    private HaloVirtualTargets _virtual = new();
    private bool _loadingVirtual;
    private (int Bass, int Mid, int Treble)? _lastCurve;
    private HaloPixels? _curve;
    [ObservableProperty] public partial bool IsSpeakerPreview { get; set; }
    [ObservableProperty] public partial int VirtualInput { get; set; }
    [ObservableProperty] public partial int VirtualVolume { get; set; } = 10;
    [ObservableProperty] public partial int VirtualPreset { get; set; }
    [ObservableProperty] public partial int BassGain { get; set; }
    [ObservableProperty] public partial int MidGain { get; set; }
    [ObservableProperty] public partial int TrebleGain { get; set; }
    [ObservableProperty] public partial string VirtualStatus { get; set; } = "";
    public string[] PresetNames { get; } = HaloAudioState.Presets.Select(p => $"{p.Id} · {p.Name}").ToArray();
    [ObservableProperty] public partial int DeviceCase { get; set; }
    [ObservableProperty] public partial string[] VirtualChoices { get; set; } = [];
    [ObservableProperty] public partial int VirtualIndex { get; set; } = -1;
    public bool ChooseVirtual => VirtualInput == 0 && DeviceCase is 2 or 3;
    public bool CanConfirmVirtual => ChooseVirtual && (uint)VirtualIndex < VirtualChoices.Length;
    public bool VirtualUsb => VirtualInput == 0 && _virtual.Active != null &&
        (!ChooseVirtual || CanConfirmVirtual && VirtualChoices[VirtualIndex] == _virtual.Name);
    public bool EditingEq => VirtualUsb && VirtualPreset == 3;

    partial void OnIsSpeakerPreviewChanged(bool value)
    {
        if (value) BeginVirtual();
        else ClearDeviceDraft();
    }
    partial void OnDeviceCaseChanged(int value) => BeginVirtual();
    partial void OnVirtualInputChanged(int value) => BeginVirtual();
    partial void OnVirtualIndexChanged(int value) => ReadVirtual();

    private void BeginVirtual()
    {
        _virtual.Begin(DeviceCase);
        VirtualIndex = -1;
        VirtualChoices = _virtual.Choices;
        OnPropertyChanged(nameof(ChooseVirtual));
        ReadVirtual();
    }

    [RelayCommand]
    private void ConfirmVirtual()
    {
        if (!IsSpeakerPreview || !CanConfirmVirtual) return;
        _virtual.Confirm(VirtualChoices[VirtualIndex]);
        ReadVirtual();
    }

    private void ReadVirtual()
    {
        // 先整体载入新目标，不能让音量更新回调把旧目标的音效写到新目标。
        _loadingVirtual = true;
        try
        {
            var state = VirtualUsb ? _virtual.Active?.Read() : null;
            VirtualVolume = state?.Volume ?? 0;
            VirtualPreset = state is { } saved ? Array.FindIndex(HaloAudioState.Presets, p => p.Id == saved.Preset) : -1;
            ClearDeviceDraft();
            LoadDeviceDraft(VirtualUsb ? _virtual.Active?.Lab.Settings : null);
        }
        finally { _loadingVirtual = false; }
        OnPropertyChanged(nameof(CanConfirmVirtual));
        OnPropertyChanged(nameof(VirtualUsb));
        OnPropertyChanged(nameof(EditingEq));
        DrawSpeaker();
    }

    partial void OnVirtualPresetChanged(int value)
    {
        OnPropertyChanged(nameof(EditingEq));
        DeviceSettingChanged();
    }

    partial void OnVirtualVolumeChanged(int value) => DeviceSettingChanged();
    partial void OnBassGainChanged(int value) => DeviceSettingChanged();
    partial void OnMidGainChanged(int value) => DeviceSettingChanged();
    partial void OnTrebleGainChanged(int value) => DeviceSettingChanged();

    [RelayCommand]
    private void ResetVirtualSpeaker()
    {
        _virtual = new();
        DeviceCase = 0;
        VirtualInput = 0;
        BassGain = MidGain = TrebleGain = 0;
        BeginVirtual();
    }

    private void DrawSpeaker()
    {
        if (!IsSpeakerPreview || _loadingVirtual) return;
        if (VirtualInput != 0)
        {
            VirtualStatus = "模拟蓝牙模式 · USB 参数不可读，请切回 USB";
            PreviewFrame = new("USB 已断开", Protocol.Layout.Center);
            return;
        }
        if (!VirtualUsb || _virtual.Active is not { } speaker)
        {
            VirtualStatus = DeviceCase switch
            {
                2 or 3 when CanConfirmVirtual => "请确认模拟连接，确认前不使用旧参数",
                4 => "模拟手动关灯 · 让出灯光，续播不重亮",
                5 => "模拟回复不完整 · 不沿用旧读数，不重发",
                _ => _virtual.Status
            };
            PreviewFrame = new(DeviceCase switch { 1 => "A160 未适配", 2 => "请选择目标", 3 => "请重新连接", 4 => "灯光已让出", _ => "状态未知" }, Protocol.Layout.Center);
            return;
        }
        if (!speaker.Apply(VirtualVolume, VirtualPreset) || speaker.Read() is not { } state)
        {
            VirtualStatus = "未获得完整模拟读数";
            PreviewFrame = new("状态未知", Protocol.Layout.Center);
            return;
        }
        VirtualStatus = _virtual.Name + " · " + state.Summary;
        if (DevicePreview(speaker)) return;
        if (!EditingEq)
        {
            PreviewFrame = new(state.Summary, Protocol.Layout.Center);
            return;
        }
        if (_lastCurve != (BassGain, MidGain, TrebleGain))
        {
            _curve = HaloVirtualSpeaker.Response(BassGain, MidGain, TrebleGain);
            _lastCurve = (BassGain, MidGain, TrebleGain);
        }
        PreviewFrame = new("三段均衡器", Protocol.Layout.Center) { Pixels = _curve };
    }
}
