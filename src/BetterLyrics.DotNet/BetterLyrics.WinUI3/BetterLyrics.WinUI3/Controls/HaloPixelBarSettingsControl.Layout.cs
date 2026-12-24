using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;

namespace BetterLyrics.WinUI3.Controls;

public sealed partial class HaloPixelBarSettingsControl
{
    private static readonly (string Name, HaloPart[] Parts)[] Library =
    [
        ("时间与日期", [HaloPart.Time, HaloPart.Weekday, HaloPart.Date]),
        ("音乐", [HaloPart.Title, HaloPart.Artist, HaloPart.Elapsed, HaloPart.Duration, HaloPart.Progress]),
        ("系统与硬件", [HaloPart.Cpu, HaloPart.Memory, HaloPart.Uptime, HaloPart.Battery, HaloPart.Network,
            HaloPart.Disk, HaloPart.Gpu, HaloPart.VideoMemory, HaloPart.Fps, HaloPart.CpuTemperature,
            HaloPart.GpuTemperature, HaloPart.Controller, HaloPart.PeripheralBattery]),
        ("个人信息", [HaloPart.Weather, HaloPart.Event, HaloPart.Phrase, HaloPart.Agenda, HaloPart.Range, HaloPart.Rain]),
        ("Herdr", [HaloPart.Waiting, HaloPart.Phase]),
        ("外部数据与留白", [HaloPart.External, HaloPart.Space])
    ];
    private enum Kind { Part, Column, Member, Insert }
    private sealed record Spot(Kind Kind, int At);
    private (Spot Spot, HaloLayoutEdit Origin)? _drag;
    private HaloPart _part;
    private bool _refreshing;
    private int[] _destinations = [];

    private static string ColumnName(HaloColumn column) =>
        column.Seconds > 0 ? $"轮播 · {column.Items.Length} 项" : HaloLayout.Label(column.Items[0].Part);

    private void RefreshEditor()
    {
        var edit = ViewModel.Editor;
        _refreshing = true;
        try
        {
            var scene = (HaloScene)ViewModel.LayoutIndex;
            var columns = edit.Row.Columns;
            var group = edit.Group;
            var item = edit.Item;
            var label = HaloLayout.Label(item.Part);
            int cells = columns.Sum(c => c.Width);
            bool space = item.Part == HaloPart.Space;
            bool rotate = group.Seconds > 0;
            RowBudget.Text = cells > Protocol.LineCells ? $"已超出 {cells - Protocol.LineCells} 格"
                : $"已用 {cells} / {Protocol.LineCells} 格   ·   剩余 {Protocol.LineCells - cells} 格";
            GroupTitle.Text = $"第 {edit.Column + 1} 列   ·   {ColumnName(group)}";
            ItemTitle.Text = $"{(rotate ? $"第 {edit.Index + 1} 项   ·   " : "")}{label}";
            ColumnLeft.IsEnabled = edit.Column > 0;
            ColumnRight.IsEnabled = edit.Column < columns.Length - 1;
            RemovePart.IsEnabled = columns.Length > 1 || group.Items.Length > 1;
            RemovePart.Content = rotate && group.Items.Length == 1 ? "移除整列" : "移除组件";
            ColumnCells.Value = group.Width;
            ColumnInterval.Value = rotate ? group.Seconds : ViewModel.DefaultSeconds;
            MainColumn.IsChecked = group.Primary;
            AlertColumn.IsChecked = group.Alert;
            GroupSettings.Visibility = rotate ? Visibility.Visible : Visibility.Collapsed;
            EarlierItem.IsEnabled = edit.Index > 0;
            LaterItem.IsEnabled = edit.Index + 1 < group.Items.Length;
            ItemSettings.Visibility = space ? Visibility.Collapsed : Visibility.Visible;
            ItemAlign.SelectedIndex = item.Align;
            string[] formats = item.Part switch
            {
                HaloPart.Time => ["24 小时", "12 小时"],
                HaloPart.Date => ["06/18", "06月18日"],
                HaloPart.Waiting => ["零时跳过", "显示零"],
                HaloPart.Cpu or HaloPart.Memory or HaloPart.Progress or HaloPart.Battery => ["常规", "紧凑"],
                _ => []
            };
            ItemFormat.Visibility = formats.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ItemFormat.ItemsSource = formats;
            ItemFormat.SelectedIndex = formats.Length == 0 ? -1 : item.Format;
            ExternalSettings.Visibility = item.Part == HaloPart.External ? Visibility.Visible : Visibility.Collapsed;
            BindingHint.Text = item.Path == null ? "未绑定 · 仅预览示例，音响会跳过"
                : $"已绑定 {Path.GetFileName(item.Path)} · 预览仍用示例";
            ClearBinding.IsEnabled = item.Path != null;
            UndoEdit.IsEnabled = ViewModel.CanUndoLayout;
            UndoPreset.Visibility = ViewModel.CanUndoTrial ? Visibility.Visible : Visibility.Collapsed;
            ResetLayout.IsEnabled = !ViewModel.OriginalLayout;
            if (CopyPicker.SelectedIndex < 0 || CopyPicker.SelectedIndex == (int)scene)
                CopyPicker.SelectedIndex = scene == HaloScene.Day ? 1 : 0;
            if (PresetPicker.SelectedIndex < 0) PresetPicker.SelectedIndex = 0;
            var error = HaloLayout.Error(edit.Row, scene);
            ExportLayout.IsEnabled = error == null;
            LayoutHelp.Text = error != null ? "预览保留上次有效布局。修正后才能应用。"
                : (ViewModel.OriginalLayout ? "沿用原布局。首次调整后改用自定义列。" : "拖到 ＋ 并排，拖入列中轮播。") +
                (scene is HaloScene.Day or HaloScene.Night ? ViewModel.ClockSource ? "" : " 需切到信息钟才会上屏。"
                    : ViewModel.ScreenFollowPlayback ? "" : " 需开启屏幕跟随播放才会上屏。");
            ItemHint.Text = !HaloLayout.Supports(item.Part, scene) ? "此场景无法使用，请替换选中项。"
                : item.Part switch
                {
                    HaloPart.Title or HaloPart.Artist or HaloPart.Phrase or HaloPart.Agenda or HaloPart.Event
                        => "长文字按完整字形分页，其他列保持原位。",
                    HaloPart.Waiting => "只显示等待回答或批准的数量。新增提醒在数据来源中设置。",
                    HaloPart.Phase => "需在 Herdr 和本页数据来源中开启阶段共享。",
                    HaloPart.Space => "此列只占位置。",
                    HaloPart.External => "只读本机 JSON。过期或带数字的读数放不下时跳过。",
                    >= HaloPart.Weather and <= HaloPart.PeripheralBattery => "在「数据来源」里设置读取权限。读数缺失时该列留空。",
                    _ => $"至少 {HaloLayout.Minimum(item)} 格。数值和单位整项显示。"
                };
            _destinations = Enumerable.Range(0, columns.Length).Where(i => i != edit.Column &&
                columns[i].Items[0].Part != HaloPart.Space && columns[i].Items.Length < 32).ToArray();
            Destination.ItemsSource = _destinations.Select(i => $"{i + 1} · {ColumnName(columns[i])}").ToArray();
            Destination.SelectedIndex = _destinations.Length > 0 ? 0 : -1;
            GroupTransfer.Visibility = !space && _destinations.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ColumnsStrip.Children.Clear();
            for (int i = 0; i <= columns.Length; i++)
            {
                Chip(ColumnsStrip, "＋", new(Kind.Insert, i), false, $"在位置 {i + 1} 插入选中的组件");
                if (i < columns.Length)
                {
                    var col = columns[i];
                    var name = ColumnName(col);
                    Chip(ColumnsStrip, $"{name}\n{col.Width} 格", new(Kind.Column, i), i == edit.Column,
                        $"第 {i + 1} 列，{name}，{col.Width} 格");
                }
            }
            MembersStrip.Children.Clear();
            if (rotate)
                for (int i = 0; i < group.Items.Length; i++)
                    Chip(MembersStrip, HaloLayout.Label(group.Items[i].Part), new(Kind.Member, i), i == edit.Index);
            if (Category.ItemsSource == null) Category.ItemsSource = Library.Select(g => g.Name).ToArray();
            if (Category.SelectedIndex < 0) Category.SelectedIndex = 0;
            RefreshLibrary();
        }
        finally { _refreshing = false; }
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Category.SelectedIndex < 0 || _refreshing) return;
        _part = Library[Category.SelectedIndex].Parts[0];
        RefreshLibrary();
    }

    private void RefreshLibrary()
    {
        var edit = ViewModel.Editor;
        PartsStrip.Children.Clear();
        foreach (var part in Library[Category.SelectedIndex].Parts)
        {
            var button = Chip(PartsStrip, HaloLayout.Label(part), new(Kind.Part, (int)part), part == _part);
            button.IsEnabled = HaloLayout.Supports(part, (HaloScene)ViewModel.LayoutIndex);
        }
        bool supported = HaloLayout.Supports(_part, (HaloScene)ViewModel.LayoutIndex);
        AddPart.IsEnabled = supported && edit.Row.Columns.Length < Protocol.LineCells;
        AddToGroup.IsEnabled = supported && _part != HaloPart.Space && edit.Item.Part != HaloPart.Space && edit.Group.Items.Length < 32;
        ReplacePart.IsEnabled = supported && (_part != HaloPart.Space || edit.Group.Seconds == 0) && edit.Item.Part != _part;
        LibraryHint.Text = supported ? $"已选 {HaloLayout.Label(_part)} · 建议 {HaloLayout.Width(_part)} 格。点 ＋ 可插入指定位置。"
            : "音乐组件仅在间奏、尾奏或纯音乐布局中可用。";
    }

    private Button Chip(Panel panel, string text, Spot spot, bool selected, string? name = null)
    {
        bool insert = spot.Kind == Kind.Insert;
        var button = new Button
        {
            Content = text, Tag = spot, CanDrag = !insert, AllowDrop = spot.Kind != Kind.Part,
            MinWidth = insert ? 22 : 38, MinHeight = insert ? 46 : 32, FontSize = 13,
            Padding = new Thickness(insert ? 2 : 9, 5, insert ? 2 : 9, 5),
            Style = (Style)Resources[selected ? "HaloSelectedChip" : insert ? "HaloInsertChip" : "HaloPartChip"]
        };
        AutomationProperties.SetName(button, (name ?? text) + (selected ? "，已选中" : ""));
        button.Click += SelectChip;
        if (!insert)
        {
            button.DragStarting += StartLayoutDrag;
            button.DropCompleted += (_, _) => _drag = null;
        }
        if (button.AllowDrop)
        {
            button.DragOver += DragLayout;
            button.Drop += DropLayout;
        }
        panel.Children.Add(button);
        return button;
    }

    private void SelectChip(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        var spot = (Spot)button.Tag;
        bool keyboard = button.FocusState == FocusState.Keyboard;
        var vm = ViewModel;
        switch (spot.Kind)
        {
            case Kind.Part: _part = (HaloPart)spot.At; RefreshLibrary(); break;
            case Kind.Column: vm.SelectLayoutItem(spot.At); break;
            case Kind.Member: vm.SelectLayoutItem(vm.Editor.Column, spot.At); break;
            default:
                if (AddPart.IsEnabled) vm.EditLayout(vm.Editor.Place(spot.At, true, vm.DefaultSeconds, _part));
                break;
        }
        if (!keyboard) return;
        var panel = spot.Kind switch { Kind.Part => PartsStrip, Kind.Member => MembersStrip, _ => ColumnsStrip };
        panel.Children.OfType<Button>().FirstOrDefault(b => Equals(b.Tag, spot))?.Focus(FocusState.Keyboard);
    }

    private void StartLayoutDrag(UIElement sender, DragStartingEventArgs args)
    {
        var spot = (Spot)((Button)sender).Tag;
        _drag = (spot, ViewModel.Editor);
        // 只使用当前控件持有的选择，不把列内容或本机路径放入拖放数据。
        args.Data.SetText("HaloLayout");
        args.Data.RequestedOperation = spot.Kind == Kind.Part ? DataPackageOperation.Copy : DataPackageOperation.Move;
    }

    private void DragLayout(object sender, DragEventArgs args)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Origin, ViewModel.Editor)) return;
        args.AcceptedOperation = drag.Spot.Kind == Kind.Part ? DataPackageOperation.Copy : DataPackageOperation.Move;
        args.Handled = true;
    }

    private void DropLayout(object sender, DragEventArgs args)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Origin, ViewModel.Editor)) return;
        _drag = null;
        args.Handled = true;
        var target = (Spot)((Button)sender).Tag;
        var source = drag.Origin;
        if (drag.Spot.Kind == Kind.Column) source = new(source.Row, drag.Spot.At);
        if (drag.Spot.Kind == Kind.Member) source = source with { Index = drag.Spot.At };
        var add = drag.Spot.Kind == Kind.Part ? (HaloPart?)drag.Spot.At : null;
        PlaceLayout(source, target.Kind, target.At, add, drag.Spot.Kind == Kind.Column);
    }

    private void PlaceLayout(HaloLayoutEdit source, Kind kind, int at, HaloPart? add, bool whole)
    {
        int target = kind == Kind.Member ? ViewModel.Editor.Column : at;
        int? before = kind == Kind.Member ? at : null;
        if (whole && source.Group.Items.Length > 1)
        {
            if (kind == Kind.Insert) ViewModel.EditLayout(source.MoveColumn(target));
            else LayoutHelp.Text = "轮播组不能嵌套。整列请拖到加号上，单个组件可直接拖入其他列。";
            return;
        }
        if (whole && target == source.Column && kind == Kind.Column) return;
        var next = source.Place(target, kind == Kind.Insert, ViewModel.DefaultSeconds, add, before);
        if (ReferenceEquals(next, source)) LayoutHelp.Text = "此处无法放入。留白需独占一列，每组最多 32 项。";
        else ViewModel.EditLayout(next);
    }

    private void LayoutValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_refreshing || DataContext == null || !ViewModel.EditingLayout) return;
        if (!double.IsFinite(args.NewValue)) { RefreshEditor(); return; }
        var edit = ViewModel.Editor;
        int value = (int)Math.Round(args.NewValue);
        ViewModel.EditLayout(edit.Update(sender == ColumnCells ? edit.Group with { Width = value }
            : edit.Group with { Seconds = value }));
    }

    private void LayoutSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshing || DataContext == null || !ViewModel.EditingLayout || ((ComboBox)sender).SelectedIndex < 0) return;
        var edit = ViewModel.Editor;
        ViewModel.EditLayout(edit.Replace(ReferenceEquals(sender, ItemAlign) ? edit.Item with { Align = ItemAlign.SelectedIndex }
            : edit.Item with { Format = ItemFormat.SelectedIndex }));
    }

    private void LayoutAction(object sender, RoutedEventArgs args)
    {
        var vm = ViewModel;
        var edit = vm.Editor;
        switch (((FrameworkElement)sender).Tag)
        {
            case "Undo": vm.UndoLayout(false); break;
            case "UndoPreset": vm.UndoLayout(true); break;
            case "Original": vm.RestoreLayout(); break;
            case "Preset" when PresetPicker.SelectedIndex >= 0: vm.UsePreset(PresetPicker.SelectedIndex); break;
            case "Copy": vm.CopyLayout(CopyPicker.SelectedIndex); break;
            case "Left": vm.EditLayout(edit.MoveColumn(edit.Column - 1)); break;
            case "Right": vm.EditLayout(edit.MoveColumn(edit.Column + 2)); break;
            case "Remove": vm.EditLayout(edit.Remove()); break;
            case "Earlier": vm.EditLayout(edit.Place(edit.Column, false, vm.DefaultSeconds, before: edit.Index - 1)); break;
            case "Later": vm.EditLayout(edit.Place(edit.Column, false, vm.DefaultSeconds, before: edit.Index + 2)); break;
            case "Split": vm.EditLayout(edit.Group.Items.Length == 1
                ? edit.Update(edit.Group with { Seconds = 0, Primary = false })
                : edit.Place(edit.Column + 1, true, vm.DefaultSeconds)); break;
            case "Transfer" when Destination.SelectedIndex >= 0:
                vm.EditLayout(edit.Place(_destinations[Destination.SelectedIndex], false, vm.DefaultSeconds)); break;
            case "Add": vm.EditLayout(edit.Place(edit.Column + 1, true, vm.DefaultSeconds, _part)); break;
            case "Join": vm.EditLayout(edit.Place(edit.Column, false, vm.DefaultSeconds, _part)); break;
            case "Replace": vm.EditLayout(edit.Replace(new(_part))); break;
            case "Primary": vm.EditLayout(edit.Update(edit.Group with { Primary = MainColumn.IsChecked == true })); break;
            case "Alert": vm.EditLayout(edit.Update(edit.Group with { Alert = AlertColumn.IsChecked == true })); break;
            case "Unbind": vm.EditLayout(edit.Replace(edit.Item with { Path = null })); break;
        }
    }
}
