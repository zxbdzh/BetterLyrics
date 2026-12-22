using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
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
        if (InRotation) EditNight = PreviewPeriod == 1;
    }

    [ObservableProperty] public partial string RotationInfo { get; set; } = "";
    [ObservableProperty] public partial int NoticeExample { get; set; }
    [ObservableProperty] public partial string ReminderInfo { get; set; } = "";
    [ObservableProperty] public partial int OrderIndex { get; set; } = -1;
    [ObservableProperty] public partial bool EditNight { get; set; }
    public sealed record PageItem(int Slot, bool Hidden)
    {
        public override string ToString() => HaloClockHome.Labels[Slot - 1] + (Hidden ? " · 已隐藏" : "");
    }
    [ObservableProperty] public partial ObservableCollection<PageItem> PageOrder { get; set; } = [];
    private readonly string[] _orders = [HaloClockTheme.DefaultOrder, HaloClockTheme.DefaultOrder];
    private readonly int[] _hidden = [0, 0];
    private int PeriodIndex => EditNight ? 1 : 0;
    partial void OnEditNightChanged(bool value)
    {
        LoadOrder();
        PreviewPeriod = PeriodIndex;
    }
    private void LoadOrder()
    {
        var index = PeriodIndex;
        PageOrder = new(_orders[index].Select(c => new PageItem(c - '0', (_hidden[index] & (1 << (c - '1'))) != 0)));
        OrderIndex = 0;
    }

    public void CommitOrder()
    {
        var order = string.Concat(PageOrder.Select(item => (char)('0' + item.Slot)));
        if (order.Length != 7 || order.Contains('0') || order.Distinct().Count() != 7) { LoadOrder(); return; }
        _orders[PeriodIndex] = order;
        PreviewPeriod = PeriodIndex;
        RefreshClockPreview();
    }

    [RelayCommand]
    private void Arrange(string action)
    {
        var i = OrderIndex;
        if (action == "Reset")
        {
            _orders[PeriodIndex] = HaloClockTheme.DefaultOrder;
            _hidden[PeriodIndex] = 0;
            LoadOrder();
        }
        else if ((uint)i < 7)
        {
            if (action == "Hide")
            {
                _hidden[PeriodIndex] ^= 1 << (_orders[PeriodIndex][i] - '1');
                LoadOrder();
                OrderIndex = i;
            }
            else
            {
                int to = action == "First" ? 0 : Math.Clamp(i + (action == "Up" ? -1 : 1), 0, 6);
                PageOrder.Move(i, to);
                OrderIndex = to;
            }
        }
        CommitOrder();
    }
}
