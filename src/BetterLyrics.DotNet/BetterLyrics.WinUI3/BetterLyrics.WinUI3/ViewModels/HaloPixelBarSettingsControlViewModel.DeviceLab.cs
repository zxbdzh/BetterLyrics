using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    public string[] BuiltIns { get; } = HaloDeviceLab.Scenes;
    [ObservableProperty] public partial bool DeviceExpanded { get; set; }
    [ObservableProperty] public partial int BuiltIn { get; set; }
    [ObservableProperty] public partial int ColorCard { get; set; }
    [ObservableProperty] public partial int GainR { get; set; } = 100;
    [ObservableProperty] public partial int GainG { get; set; } = 100;
    [ObservableProperty] public partial int GainB { get; set; } = 100;
    [ObservableProperty] public partial int BreathRate { get; set; } = 8;
    [ObservableProperty] public partial int Shutoff { get; set; }
    [ObservableProperty] public partial int Cutoff { get; set; }
    [ObservableProperty] public partial bool VoicePrompts { get; set; } = true;
    [ObservableProperty] public partial bool SmartLight { get; set; }
    [ObservableProperty] public partial string DeviceInfo { get; set; } = "";
    [ObservableProperty] public partial string BackupInfo { get; set; } = "";
    [ObservableProperty] public partial string DeviceClock { get; set; } = "";
    [ObservableProperty] public partial string TraceHex { get; set; } = "";
    [ObservableProperty] public partial string TraceResult { get; set; } = "";
    [ObservableProperty] public partial AppColor[] DeviceStrip { get; set; } = [];
    [ObservableProperty] public partial bool RestorePending { get; set; }
    private int _visit;
    private (HaloDeviceProfile Before, HaloDeviceProfile After, int Visit)? _pendingRestore;
    private HaloDeviceProfile DeviceDraft => new(VirtualVolume, VirtualPreset, BassGain, MidGain, TrebleGain,
        BuiltIn, GainR, GainG, GainB, BreathRate, Shutoff, Cutoff, VoicePrompts, SmartLight);

    // 任何参数变化都撤销旧差异，改回原值也不能复用上一次确认。
    private void DeviceSettingChanged()
    {
        if (_loadingVirtual) return;
        if (_pendingRestore is { } pending && pending.Before != DeviceDraft)
        {
            _pendingRestore = null;
            RestorePending = false;
            BackupInfo = "参数已改变，请重新打开备份。";
        }
        DrawSpeaker();
    }

    partial void OnGainRChanged(int value) => DeviceSettingChanged();
    partial void OnGainGChanged(int value) => DeviceSettingChanged();
    partial void OnGainBChanged(int value) => DeviceSettingChanged();
    partial void OnBuiltInChanged(int value) => DeviceSettingChanged();
    partial void OnBreathRateChanged(int value) => DeviceSettingChanged();
    partial void OnShutoffChanged(int value) => DeviceSettingChanged();
    partial void OnCutoffChanged(int value) => DeviceSettingChanged();
    partial void OnVoicePromptsChanged(bool value) => DeviceSettingChanged();
    partial void OnSmartLightChanged(bool value) => DeviceSettingChanged();

    private void ClearDeviceDraft()
    {
        _visit++;
        _pendingRestore = null;
        RestorePending = false;
        DeviceInfo = BackupInfo = TraceHex = TraceResult = DeviceClock = "";
        DeviceStrip = [];
        ColorCard = 0;
    }

    private void LoadDeviceDraft(HaloDeviceProfile? profile)
    {
        var p = profile ?? HaloDeviceProfile.Default;
        (BassGain, MidGain, TrebleGain) = (p.Bass, p.Mid, p.Treble);
        (GainR, GainG, GainB) = (p.Red, p.Green, p.Blue);
        (BuiltIn, BreathRate, Shutoff, Cutoff) = (p.Scene, p.BreathingRate, p.Standby, p.PowerDown);
        (VoicePrompts, SmartLight) = (p.Prompts, p.SmartLight);
    }

    private bool DevicePreview(HaloVirtualSpeaker speaker)
    {
        var profile = DeviceDraft;
        if (!speaker.Lab.Apply(profile) || !DeviceExpanded) return false;
        var now = Environment.TickCount64;
        var clock = speaker.Lab.Clock(now);
        DeviceClock = clock is { } t ? $"模拟内部时钟 {t:yyyy-MM-dd HH:mm:ss}" : "模拟时钟尚未对时";
        var card = HaloDeviceLab.Chart[Math.Clamp(ColorCard, 0, HaloDeviceLab.Chart.Length - 1)];
        var color = profile.Calibrate(card);
        DeviceInfo = $"{_virtual.Name} · {BuiltIns[BuiltIn]} · #{card.R:X2}{card.G:X2}{card.B:X2} → #{color.R:X2}{color.G:X2}{color.B:X2}";
        DeviceStrip = HaloStrip.Preview(HaloAmbientLightMode.Breathing, card, 2, now / (12000d - 960 * BreathRate));
        if (EditingEq) return false;
        var label = BuiltIn < 11 && clock != null ? $"{clock:HH:mm:ss}  {BuiltIns[BuiltIn]}" : BuiltIns[BuiltIn];
        PreviewFrame = new(label, Protocol.Layout.Center) { Tint = color };
        return true;
    }

    [RelayCommand]
    private void SimulateSetting(string action)
    {
        if (!IsSpeakerPreview || !VirtualUsb || _virtual.Active is not { } speaker) return;
        switch (action)
        {
            case "Sync": speaker.Lab.Sync(DateTime.Now, Environment.TickCount64); break;
            case "White": GainR = GainG = GainB = 100; break;
            case "Check":
                DrawSpeaker();
                TraceResult = speaker.Lab.Check(speaker);
                return;
            case "Trace":
                if (TraceHex.Length > 200) { TraceResult = "一条回包最多 64 字节。"; return; }
                var hex = TraceHex.Replace(" ", "").Trim();
                if (hex.Length != 128) { TraceResult = "一条回包应为 64 字节。"; return; }
                try { TraceResult = HaloDeviceLab.Inspect(Convert.FromHexString(hex)); }
                catch (FormatException) { TraceResult = "只接受一条十六进制回包。"; }
                return;
            case "Apply":
                var pending = _pendingRestore;
                RestorePending = false;
                _pendingRestore = null;
                if (pending is not { } restore || restore.Visit != _visit || restore.Before != DeviceDraft)
                {
                    BackupInfo = "目标或参数已改变，请重新打开备份。";
                    return;
                }
                _loadingVirtual = true;
                try
                {
                    LoadDeviceDraft(restore.After);
                    VirtualVolume = restore.After.Volume;
                    VirtualPreset = restore.After.PresetIndex;
                }
                finally { _loadingVirtual = false; }
                BackupInfo = "已恢复到" + _virtual.Name + "，不影响其他模拟目标。";
                break;
        }
        DrawSpeaker();
    }

    [RelayCommand]
    private async Task LocalBackupAsync(string action)
    {
        if (!IsSpeakerPreview || !VirtualUsb || _virtual.Active is not { } speaker) return;
        int visit = _visit;
        bool Current() => IsSpeakerPreview && VirtualUsb && visit == _visit && ReferenceEquals(speaker, _virtual.Active);
        _pendingRestore = null;
        RestorePending = false;
        BackupInfo = "";
        var before = DeviceDraft;
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            if (action == "Save")
            {
                var (_, path) = await picker.PickSaveFileAsync(new Dictionary<string, IList<string>>
                    { ["花再模拟配置"] = [".halosim"] }, "Halo", WindowType.SettingsWindow);
                if (path == null || !Current()) return;
                await HaloLocalFile.SaveAsync(path, before.Save());
                if (Current()) BackupInfo = "已备份打开文件框时的模拟参数。";
                return;
            }
            var (_, file) = await picker.PickSingleFileAsync([".halosim"], WindowType.SettingsWindow);
            if (file == null || !Current()) return;
            var data = await Task.Run(() =>
            {
                using var input = File.OpenRead(file);
                return HaloDeviceProfile.Open(input);
            });
            if (!Current()) return;
            if (before != DeviceDraft) { BackupInfo = "参数已改变，请重新打开备份。"; return; }
            var changes = before.Changes(data);
            BackupInfo = changes.Length == 0 ? "模拟参数相同。" : $"将覆盖{_virtual.Name}：{changes}";
            if (changes.Length == 0) return;
            _pendingRestore = (before, data, visit);
            RestorePending = true;
        }
        catch (Exception) { if (Current()) BackupInfo = "文件不可用或版本不符，保留原配置。"; }
    }
}
