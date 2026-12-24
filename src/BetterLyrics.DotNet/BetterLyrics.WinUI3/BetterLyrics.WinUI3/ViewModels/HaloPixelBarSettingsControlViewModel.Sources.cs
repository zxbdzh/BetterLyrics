using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.IO;
using System.Linq;

namespace BetterLyrics.WinUI3.ViewModels;

public sealed record HaloSourceRow(string Name, string Status, string Usage, string Action, bool Attention)
{
    internal HaloSource Source { get; init; }
}

public partial class HaloPixelBarSettingsControlViewModel
{
    [ObservableProperty] public partial HaloSourceRow[] SourceRows { get; private set; } = [];
    [ObservableProperty] public partial string[] FileSlotNames { get; private set; } = [];
    [ObservableProperty] public partial int FileSlotIndex { get; set; } = -1;
    [ObservableProperty] public partial string HiddenMeters { get; private set; } = "";
    [ObservableProperty] public partial string ReadingStatus { get; private set; } = "";
    private HaloSourceUse[] _files = [];
    private HaloSourceUse? SelectedFileSlot => (uint)FileSlotIndex < _files.Length ? _files[FileSlotIndex] : null;
    public bool HasFileSlots => _files.Length > 0;
    public bool CanUnbind => SelectedFileSlot?.Slot.Item.Path != null;
    public string FileBinding => SelectedFileSlot?.Slot.Item.Path is string path ? "已绑定 · " + Path.GetFileName(path) : "尚未绑定";
    partial void OnFileSlotIndexChanged(int value)
    {
        OnPropertyChanged(nameof(FileBinding));
        OnPropertyChanged(nameof(CanUnbind));
    }

    internal string? MissingSource(HaloItem item) => HaloLayout.MissingSource(item, DeskDraft, SharePhase, ClockPhrases, _agenda.Length);

    private void UpdateReadingStatus(long now)
    {
        var desk = DeskDraft;
        var meters = Desk.RecentReadings(now).Select(r => r.Meter).Where(desk.Allows).Distinct()
            .Select(m => HaloMeterPlan.Labels[(int)m]).ToArray();
        ReadingStatus = meters.Length > 0 ? "已有读数：" + string.Join("、", meters) : "暂无近期监测读数";
    }

    partial void OnHerdrStatusChanged(string value)
    {
        if (ViewingSources) RefreshSources();
    }

    private void RefreshSources(bool selectFile = false)
    {
        var uses = HaloLayout.Sources(_layouts, Draft).ToLookup(u => u.Source);
        var desk = DeskDraft;
        var files = uses[HaloSource.External].ToArray();
        if (selectFile || !_files.SequenceEqual(files))
        {
            // 文件属于场景内的具体组员，即使多个组件引用同一个文件也不合并。
            var index = selectFile ? Array.FindIndex(files, f => Editor != null && f.Scene == _scene &&
                f.Slot.Column == Editor.Column && f.Slot.Index == Editor.Index) : FileSlotIndex;
            _files = files;
            FileSlotNames = files.Select(f => $"{LayoutScenes[(int)f.Scene]} · 第 {f.Slot.Column + 1} 列" +
                (f.Slot.Group.Seconds > 0 ? $" · 轮播 {f.Slot.Index + 1}" : "")).ToArray();
            FileSlotIndex = files.Length == 0 ? -1 : Math.Clamp(index, 0, files.Length - 1);
            OnPropertyChanged(nameof(HasFileSlots));
            OnPropertyChanged(nameof(FileBinding));
            OnPropertyChanged(nameof(CanUnbind));
        }

        HaloSourceRow Row(HaloSource source, string name, string status, string action)
        {
            var slots = uses[source];
            var scenes = slots.Select(u => LayoutScenes[(int)u.Scene]).Distinct().ToList();
            if (source == HaloSource.Herdr)
            {
                if (DayReminders && !scenes.Contains("白天")) scenes.Add("白天提醒");
                if (NightReminders && !scenes.Contains("夜间")) scenes.Add("夜间提醒");
            }
            var missing = slots.Select(u => HaloLayout.MissingSource(u.Slot.Item, desk, SharePhase, ClockPhrases, _agenda.Length))
                .OfType<string>().Distinct().ToArray();
            var usage = scenes.Count == 0 ? "未使用" : string.Join("、", scenes);
            if (missing.Length > 0)
                status = source == HaloSource.External ? $"{status} · {missing[0]}" : string.Join("、", missing);
            return new(name, status, usage, action, missing.Length > 0) { Source = source };
        }

        var hidden = HiddenMeterMask();
        HiddenMeters = string.Join("、", Enum.GetValues<HaloMeter>().Where(m => (hidden & (1 << (int)m)) != 0)
            .Select(m => HaloMeterPlan.Labels[(int)m]));
        var permissions = new[] { ShowUptime, ShowBattery, ShowHardware, ShowPeripherals, ShowGame }.Count(on => on);
        var unbound = files.Count(f => f.Slot.Item.Path == null);
        UpdateReadingStatus(Environment.TickCount64);
        HaloSourceRow[] rows = [
            Row(HaloSource.Herdr, "Herdr 提醒", HerdrStatus, "设置提醒"),
            Row(HaloSource.Computer, "CPU 与内存", "无需授权", ""),
            Row(HaloSource.Hardware, "系统与设备", permissions == 0 ? "未允许" : $"已允许 {permissions} / 5 类", "管理权限"),
            Row(HaloSource.External, "本机 JSON", files.Length == 0 ? "未添加组件" : unbound > 0 ? $"{unbound} 项未绑定" : $"已绑定 {files.Length} 项", files.Length == 0 ? "添加组件" : "绑定文件"),
            Row(HaloSource.Weather, "天气与城市", SelectedPlace?.Label ?? "未选择城市", "设置城市"),
            Row(HaloSource.Personal, "短句与纪念日", (string.IsNullOrWhiteSpace(ClockPhrases), EventDate == null) switch
                { (true, true) => "未设置", (false, true) => "已填写短句", (true, false) => "已设纪念日", _ => "已设置" }, "编辑内容"),
            Row(HaloSource.Agenda, "本地日程", _agenda.Length == 0 ? "未导入" : $"本次会话 · {_agenda.Length} 项", "管理日程")
        ];
        if (!SourceRows.SequenceEqual(rows)) SourceRows = rows;
    }

    // 旧版还记有单项屏蔽。打开大类不等于同意恢复所有指标，只恢复本次布局用到的项。
    private int HiddenMeterMask() => HaloLayout.Sources(_layouts, Draft)
        .Select(u => u.Slot.Item.Part).Where(p => p is >= HaloPart.Network and <= HaloPart.PeripheralBattery)
        .Aggregate(0, (mask, p) => mask | (1 << (p - HaloPart.Network))) & _meterPlan.Hidden;

    [RelayCommand]
    private void RestoreMeters()
    {
        if (!ViewingSources) return;
        _meterPlan = _meterPlan with { Hidden = _meterPlan.Hidden & ~HiddenMeterMask() };
        MarkDraft();
    }

    private void BindFile(HaloSourceUse file, string? path)
    {
        if (!ReferenceEquals(file.Slot.Row, _layouts.Get(file.Scene)) || file.Slot.Item.Path == path) return;
        // 只改文件关联；即使用户正修复超宽布局，也不顺带调整列宽。
        var slot = file.Slot;
        var items = slot.Group.Items.ToArray();
        items[slot.Index] = slot.Item with { Path = path };
        var edit = slot.Update(slot.Group with { Items = items });
        SetLayout(edit.Row, target: file.Scene);
    }

    [RelayCommand]
    private void UnbindFile()
    {
        if (ViewingSources && SelectedFileSlot is { } file) BindFile(file, null);
    }
}
