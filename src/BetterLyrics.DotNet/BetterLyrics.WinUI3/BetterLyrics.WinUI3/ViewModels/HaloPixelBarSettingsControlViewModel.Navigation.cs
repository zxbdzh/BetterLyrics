using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    private static readonly int[][] Sections = [[0, 1, 6, 3, 5, 13], [4, 2, 7, 8, 9], [10, 12, 4], [11]];
    private static readonly string[] Scenes = ["白天时钟", "夜间时钟", "播放进度", "提醒示例", "歌词演示", "Herdr 实时",
        "桌面信息", "自定义频谱", "导入动画", "像素宠物", "氛围灯演示", "模拟音响", "节奏对照", "像素钟面"];
    private static int? _lastScene;
    private static int _lastSection;
    private bool _syncingScene;
    public string[] SceneNames => Sections[Section].Select(i => Scenes[i]).ToArray();
    public bool InDesk => Section == 0;
    public bool InPixels => Section == 1;
    public bool InLights => Section == 2;
    public bool InDevice => Section == 3;
    public bool InReminder => PreviewPeriod == (int)HaloPreviewScene.Reminder;
    public bool InSignal => IsHerdrPreview || IsLyricDemo;
    public bool InRotation => PreviewPeriod is 0 or 1;
    public bool InPixelClock => PreviewPeriod == (int)HaloPreviewScene.PixelClock;
    [ObservableProperty] public partial int PixelFace { get; set; }
    partial void OnPixelFaceChanged(int value)
    {
        if (InPixelClock && _statusTimer != null) RefreshClockPreview();
    }
    public int Section
    {
        get;
        set
        {
            if ((uint)value >= Sections.Length || !SetProperty(ref field, value)) return;
            _syncingScene = true;
            OnPropertyChanged(nameof(SceneNames));
            OnPropertyChanged(nameof(InDesk));
            OnPropertyChanged(nameof(InPixels));
            OnPropertyChanged(nameof(InLights));
            OnPropertyChanged(nameof(InDevice));
            _syncingScene = false;
            if (!Sections[value].Contains(PreviewPeriod)) PreviewPeriod = Sections[value][0];
            else SyncSection();
        }
    }
    public int SceneIndex
    {
        get => Array.IndexOf(Sections[Section], PreviewPeriod);
        set { if (!_syncingScene && (uint)value < Sections[Section].Length) PreviewPeriod = Sections[Section][value]; }
    }

    private void SyncSection()
    {
        if (!Sections[Section].Contains(PreviewPeriod))
            Section = Array.FindIndex(Sections, s => s.Contains(PreviewPeriod));
        _lastScene = PreviewPeriod;
        _lastSection = Section;
        OnPropertyChanged(nameof(SceneIndex));
        OnPropertyChanged(nameof(InRotation));
        OnPropertyChanged(nameof(InPixelClock));
        OnPropertyChanged(nameof(InReminder));
        OnPropertyChanged(nameof(InSignal));
    }

    [ObservableProperty] public partial string RotationInfo { get; set; } = "";
    [ObservableProperty] public partial int NoticeExample { get; set; }
    [ObservableProperty] public partial string ReminderInfo { get; set; } = "";
    // 各时段保留完整顺序，清单只列已选项。移除暂时隐藏槽位，重新添加时回到原位。
    private readonly string[] _orders = [HaloClockTheme.AllSlots, HaloClockTheme.AllSlots];
    private readonly int[] _hidden = [0, 0];
    [ObservableProperty] public partial string[] SelectedPages { get; set; } = [];
    [ObservableProperty] public partial int SelectedPage { get; set; } = -1;
    private int TrialPeriod => IsTrialNight ? 1 : 0;
    private bool IsSelected(int slot) => (IsTrialNight ? Draft.Night : Draft.Day).Selected(slot);

    public bool Slot1 { get => IsSelected(1); set => SelectSlot(1, value); }
    public bool Slot2 { get => IsSelected(2); set => SelectSlot(2, value); }
    public bool Slot3 { get => IsSelected(3); set => SelectSlot(3, value); }
    public bool Slot4 { get => IsSelected(4); set => SelectSlot(4, value); }
    public bool Slot5 { get => IsSelected(5); set => SelectSlot(5, value); }
    public bool Slot6 { get => IsSelected(6); set => SelectSlot(6, value); }
    public bool Slot7 { get => IsSelected(7); set => SelectSlot(7, value); }
    public bool Slot8 { get => IsSelected(8); set => SelectSlot(8, value); }
    public bool Slot9 { get => IsSelected(9); set => SelectSlot(9, value); }
    public bool Slot10 { get => IsSelected(10); set => SelectSlot(10, value); }
    public bool Slot11 { get => IsSelected(11); set => SelectSlot(11, value); }
    public bool Slot12 { get => IsSelected(12); set => SelectSlot(12, value); }
    public bool Slot13 { get => IsSelected(13); set => SelectSlot(13, value); }
    public bool Slot14 { get => IsSelected(14); set => SelectSlot(14, value); }
    public bool Slot15 { get => IsSelected(15); set => SelectSlot(15, value); }
    public bool Slot16 { get => IsSelected(16); set => SelectSlot(16, value); }
    public bool Slot17 { get => IsSelected(17); set => SelectSlot(17, value); }
    public bool Slot18 { get => IsSelected(18); set => SelectSlot(18, value); }
    public bool Slot19 { get => IsSelected(19); set => SelectSlot(19, value); }

    private void RefreshPages()
    {
        if (!IsTrialClock) return;
        var theme = IsTrialNight ? Draft.Night : Draft.Day;
        var labels = theme.Order.Select(HaloClockTheme.Slot).Where(theme.Selected)
            .Select(i => HaloClockHome.Labels[i - 1]).ToArray();
        if (!SelectedPages.SequenceEqual(labels)) SelectedPages = labels;
        for (int i = 1; i <= HaloClockTheme.AllSlots.Length; i++) OnPropertyChanged("Slot" + i);
    }

    private void SelectSlot(int slot, bool enabled)
    {
        if (_loading || !IsTrialClock || enabled == IsSelected(slot)) return;
        int period = TrialPeriod;
        if (enabled)
        {
            // 旧设置用一组开关表示同类信息。首次添加时不能捎带启用同组其他项目。
            if (slot <= 2)
            {
                if (!(IsTrialNight ? NightComputer : DayComputer)) _hidden[period] |= 3;
                if (IsTrialNight) NightComputer = true; else DayComputer = true;
            }
            else if (slot == 7)
            {
                if (IsTrialNight) NightPhrases = true; else DayPhrases = true;
            }
            else
            {
                if (!(IsTrialNight ? NightDesk : DayDesk)) _hidden[period] |= HaloClockTheme.DeskMask;
                if (IsTrialNight) NightDesk = true; else DayDesk = true;
                if (slot == 5) ShowUptime = true;
                if (slot == 6) ShowBattery = true;
                if (slot == 9) ShowTemperatureRange = true;
                if (slot == 10) ShowRain = true;
                if (slot >= HaloClockTheme.FirstMeter)
                {
                    var meter = (HaloMeter)(slot - HaloClockTheme.FirstMeter);
                    if (meter == HaloMeter.Fps) ShowGame = true;
                    else if (meter is HaloMeter.Controller or HaloMeter.Battery) ShowPeripherals = true;
                    else ShowHardware = true;
                    _meterPlan = _meterPlan with { Hidden = _meterPlan.Hidden & ~(1 << (int)meter) };
                }
            }
            _hidden[period] &= ~(1 << (slot - 1));
        }
        else _hidden[period] |= 1 << (slot - 1);
        MarkDraft();
        RefreshPages();
    }

    [RelayCommand]
    private void MovePage(string action)
    {
        int index = SelectedPage;
        if (!IsTrialClock || (uint)index >= SelectedPages.Length) return;
        var order = _orders[TrialPeriod].ToCharArray();
        var visible = Enumerable.Range(0, order.Length).Where(i => IsSelected(HaloClockTheme.Slot(order[i]))).ToArray();
        if (index >= visible.Length) return;
        if (action == "Hide") { SelectSlot(HaloClockTheme.Slot(order[visible[index]]), false); return; }
        var next = index + (action == "Up" ? -1 : 1);
        if ((uint)next >= visible.Length) return;
        int a = visible[index], b = visible[next];
        (order[a], order[b]) = (order[b], order[a]);
        _orders[TrialPeriod] = new(order);
        MarkDraft();
        RefreshPages();
        SelectedPage = next;
    }
}
