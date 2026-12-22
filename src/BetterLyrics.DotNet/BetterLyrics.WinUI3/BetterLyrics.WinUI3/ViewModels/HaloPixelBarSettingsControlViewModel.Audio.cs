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
            var snapshot = await _haloPixelBarService.ReadAudioAsync(request.Token);
            if (!request.IsCancellationRequested)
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

    private readonly HaloVirtualSpeaker _virtual = new();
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
    public bool VirtualUsb => VirtualInput == 0;
    public bool EditingEq => VirtualUsb && VirtualPreset == 3;

    partial void OnVirtualInputChanged(int value)
    {
        _virtual.Usb = VirtualUsb;
        OnPropertyChanged(nameof(VirtualUsb));
        OnPropertyChanged(nameof(EditingEq));
        if (VirtualUsb && _virtual.Read() is { } saved)
        {
            VirtualVolume = saved.Volume;
            VirtualPreset = Array.FindIndex(HaloAudioState.Presets, p => p.Id == saved.Preset);
        }
        DrawSpeaker();
    }

    partial void OnVirtualPresetChanged(int value)
    {
        OnPropertyChanged(nameof(EditingEq));
        DrawSpeaker();
    }

    partial void OnVirtualVolumeChanged(int value) => DrawSpeaker();
    partial void OnBassGainChanged(int value) => DrawSpeaker();
    partial void OnMidGainChanged(int value) => DrawSpeaker();
    partial void OnTrebleGainChanged(int value) => DrawSpeaker();

    [RelayCommand]
    private void ResetVirtualSpeaker()
    {
        VirtualInput = 0;
        VirtualPreset = 0;
        VirtualVolume = 10;
        BassGain = MidGain = TrebleGain = 0;
        DrawSpeaker();
    }

    private void DrawSpeaker()
    {
        if (!IsSpeakerPreview) return;
        if (!_virtual.Apply(VirtualVolume, VirtualPreset) || _virtual.Read() is not { } state)
        {
            VirtualStatus = "模拟蓝牙模式 · USB 参数不可读，请切回 USB";
            PreviewFrame = new("USB 已断开", Protocol.Layout.Center);
            return;
        }
        VirtualStatus = "模拟读数 · " + state.Summary;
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
