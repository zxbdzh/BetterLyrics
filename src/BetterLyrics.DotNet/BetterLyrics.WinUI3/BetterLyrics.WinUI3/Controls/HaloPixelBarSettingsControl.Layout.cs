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
    private enum Tool { None, Inspect, Insert, Join, Replace, Templates }
    private Tool _tool;
    private int _toolScene = -1, _insertAt;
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
            if (_toolScene != ViewModel.LayoutIndex)
            {
                _toolScene = ViewModel.LayoutIndex;
                _tool = Tool.None;
                MoreLayout.IsExpanded = false;
            }
            bool inspect = _tool == Tool.Inspect;
            bool library = _tool is Tool.Insert or Tool.Join or Tool.Replace;
            EditorTools.Visibility = _tool == Tool.None ? Visibility.Collapsed : Visibility.Visible;
            Inspector.Visibility = inspect ? Visibility.Visible : Visibility.Collapsed;
            ComponentLibrary.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
            LayoutTemplates.Visibility = _tool == Tool.Templates ? Visibility.Visible : Visibility.Collapsed;
            RowBudget.Text = cells > Protocol.LineCells ? $"超出 {cells - Protocol.LineCells} 格" : $"{cells} / {Protocol.LineCells} 格";
            GroupTitle.Text = _tool switch
            {
                Tool.Insert => $"添加组件到第 {_insertAt + 1} 列",
                Tool.Join => $"加入第 {edit.Column + 1} 列的轮播",
                Tool.Replace => $"替换第 {edit.Column + 1} 列的{label}",
                Tool.Templates => "模板与跨场景复制",
                _ => $"第 {edit.Column + 1} 列  ·  {label}" + (rotate ? $"  ·  轮播 {edit.Index + 1}/{group.Items.Length}" : "")
            };
            ColumnLeft.IsEnabled = edit.Column > 0;
            ColumnRight.IsEnabled = edit.Column < columns.Length - 1;
            RemovePart.IsEnabled = columns.Length > 1 || group.Items.Length > 1;
            RemovePart.Content = rotate && group.Items.Length == 1 ? "移除整列" : "移除组件";
            ColumnCells.Value = group.Width;
            ColumnInterval.Value = rotate ? group.Seconds : ViewModel.DefaultSeconds;
            MainColumn.IsChecked = group.Primary;
            AlertColumn.IsChecked = group.Alert;
            MemberMoves.Visibility = GroupSettings.Visibility = MainColumn.Visibility = rotate ? Visibility.Visible : Visibility.Collapsed;
            AlertColumn.Visibility = AddToGroup.Visibility = space ? Visibility.Collapsed : Visibility.Visible;
            AddToGroup.IsEnabled = group.Items.Length < 32;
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
            FormatField.Visibility = formats.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ItemFormat.ItemsSource = formats;
            ItemFormat.SelectedIndex = formats.Length == 0 ? -1 : item.Format;
            ExternalSettings.Visibility = item.Part == HaloPart.External ? Visibility.Visible : Visibility.Collapsed;
            BindingHint.Text = item.Path == null ? "未绑定 · 仅预览示例，音响会跳过"
                : $"已绑定 {Path.GetFileName(item.Path)} · 预览仍用示例";
            ClearBinding.IsEnabled = item.Path != null;
            UndoEdit.IsEnabled = ViewModel.CanUndoLayout;
            UndoPreset.Content = ViewModel.UndoTrialLabel;
            UndoPreset.Visibility = UndoPreset.Content is "" ? Visibility.Collapsed : Visibility.Visible;
            ResetLayout.IsEnabled = !ViewModel.OriginalLayout;
            if (CopyPicker.SelectedIndex < 0 || CopyPicker.SelectedIndex == (int)scene)
                CopyPicker.SelectedIndex = scene == HaloScene.Day ? 1 : 0;
            if (PresetPicker.SelectedIndex < 0) PresetPicker.SelectedIndex = 0;
            var error = HaloLayout.Error(edit.Row, scene);
            ExportLayout.IsEnabled = error == null;
            int fit = Math.Clamp(group.Width, edit.MinWidth, Math.Max(edit.MinWidth, edit.MaxWidth));
            bool repair = fit != group.Width && fit <= edit.MaxWidth;
            FitColumn.Visibility = repair ? Visibility.Visible : Visibility.Collapsed;
            FitColumn.Content = $"改为 {fit} 格";
            LayoutHelp.Text = repair ? $"第 {edit.Column + 1} 列「{ColumnName(group)}」需要 {edit.MinWidth} 到 {edit.MaxWidth} 格。预览保留上次有效布局。"
                : error != null ? "预览保留上次有效布局。点列名修正后才能应用。"
                : (inspect ? "拖到列间并排，拖到列中轮播。" : "点屏幕编辑，点加号选组件。") +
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
            DrawColumns(columns, cells, inspect);
            MembersStrip.Children.Clear();
            if (inspect && rotate)
                for (int i = 0; i < group.Items.Length; i++)
                    Chip(MembersStrip, HaloLayout.Label(group.Items[i].Part), new(Kind.Member, i), i == edit.Index);
            if (library) RefreshLibrary();
        }
        finally { _refreshing = false; }
    }

    private void DrawColumns(HaloColumn[] columns, int cells, bool inspect)
    {
        ColumnsStrip.Children.Clear();
        ScreenTargets.Children.Clear();
        ScreenTargets.ColumnDefinitions.Clear();
        for (int i = 0; i <= columns.Length; i++)
        {
            var insert = new Spot(Kind.Insert, i);
            string add = $"在第 {i + 1} 列添加组件";
            Chip(ColumnsStrip, add, insert, _tool == Tool.Insert && _insertAt == i);
            if (i == columns.Length)
            {
                // 布局没有铺满时，右侧余位仍属于 32 格，不能把前面的点击区拉宽。
                if (cells < Protocol.LineCells) ScreenTarget(insert, add, Protocol.LineCells - cells, false);
                break;
            }
            var col = columns[i];
            var spot = new Spot(Kind.Column, i);
            string name = ColumnName(col);
            bool active = i == ViewModel.Editor.Column && (inspect || _tool is Tool.Join or Tool.Replace);
            string title = $"第 {i + 1} 列，{name}，{col.Width} 格";
            Chip(ColumnsStrip, name, spot, active && !(inspect && col.Seconds > 0), title);
            ScreenTarget(spot, title, col.Width, active);
        }
    }

    private void ScreenTarget(Spot spot, string name, int width, bool selected)
    {
        int index = ScreenTargets.ColumnDefinitions.Count;
        ScreenTargets.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        var target = Chip(ScreenTargets, name, spot, selected);
        Grid.SetColumn(target, index);
        if (selected) target.BorderThickness = new Thickness(3);
    }

    private void RefreshLibrary()
    {
        var edit = ViewModel.Editor;
        PartsStrip.Children.Clear();
        foreach (var (name, parts) in Library)
        {
            var row = new CommunityToolkit.WinUI.Controls.WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 5 };
            foreach (var part in parts)
            {
                if (!HaloLayout.Supports(part, (HaloScene)ViewModel.LayoutIndex)) continue;
                if (part == HaloPart.Space && (_tool == Tool.Join || _tool == Tool.Replace && edit.Group.Seconds > 0)) continue;
                string label = HaloLayout.Label(part);
                var button = Chip(row, label, new(Kind.Part, (int)part), false, $"{label}，建议 {HaloLayout.Width(part)} 格");
                button.IsEnabled = _tool != Tool.Replace || part != edit.Item.Part;
            }
            if (row.Children.Count == 0) continue;
            PartsStrip.Children.Add(new TextBlock { Text = name, FontSize = 12, Margin = new Thickness(0, 3, 0, 0) });
            PartsStrip.Children.Add(row);
        }
        LibraryHint.Text = "点组件放入指定位置，也可拖到屏幕。拖到列间并排，拖到列中轮播。";
    }

    private Button Chip(Panel panel, string text, Spot spot, bool selected, string? name = null)
    {
        bool insert = spot.Kind == Kind.Insert;
        bool screen = panel == ScreenTargets;
        var button = new Button
        {
            Tag = spot, CanDrag = !insert, AllowDrop = spot.Kind != Kind.Part,
            Style = (Style)Resources[screen ? "HaloScreenTarget" : selected ? "HaloSelectedChip" : insert ? "HaloInsertChip" : "HaloPartChip"]
        };
        if (!screen)
        {
            button.Content = insert ? new FontIcon { Glyph = "\uE710", FontSize = 12 } : text;
            button.MinWidth = insert ? 28 : 38;
            button.MinHeight = 32;
            button.FontSize = 13;
            button.Padding = new Thickness(insert ? 3 : 9, 4, insert ? 3 : 9, 4);
        }
        AutomationProperties.SetName(button, (name ?? text) + (selected ? "，已选中" : ""));
        ToolTipService.SetToolTip(button, name ?? text);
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

    private void OpenTool(Tool tool, int position = 0)
    {
        _tool = tool;
        _insertAt = position;
        RefreshEditor();
    }

    private void SelectChip(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        var spot = (Spot)button.Tag;
        bool keyboard = button.FocusState == FocusState.Keyboard;
        var vm = ViewModel;
        var edit = vm.Editor;
        switch (spot.Kind)
        {
            case Kind.Part:
                var part = (HaloPart)spot.At;
                if (_tool == Tool.Replace) ApplyPlacement(edit, edit.Replace(new(part)));
                else PlaceLayout(edit, _tool == Tool.Insert ? Kind.Insert : Kind.Column,
                    _tool == Tool.Insert ? _insertAt : edit.Column, part, false);
                break;
            case Kind.Column:
                _tool = Tool.Inspect;
                vm.SelectLayoutItem(spot.At, vm.VisibleLayoutItem(spot.At));
                break;
            case Kind.Member:
                vm.SelectLayoutItem(edit.Column, spot.At);
                break;
            case Kind.Insert:
                OpenTool(Tool.Insert, spot.At);
                break;
        }
        if (!keyboard) return;
        if (ComponentLibrary.Visibility == Visibility.Visible)
            PartsStrip.Children.OfType<Panel>().SelectMany(p => p.Children.OfType<Button>()).FirstOrDefault(b => b.IsEnabled)?.Focus(FocusState.Keyboard);
        else
        {
            Panel panel = spot.Kind == Kind.Member ? MembersStrip : ColumnsStrip;
            var focus = spot.Kind == Kind.Member ? spot : new Spot(Kind.Column, vm.Editor.Column);
            panel.Children.OfType<Button>().FirstOrDefault(b => Equals(b.Tag, focus))?.Focus(FocusState.Keyboard);
        }
    }

    private void StartLayoutDrag(UIElement sender, DragStartingEventArgs args)
    {
        var spot = (Spot)((Button)sender).Tag;
        _drag = (spot, ViewModel.Editor);
        // 只使用当前控件持有的选择，不把列内容或本机路径放入拖放数据。
        args.Data.SetText("HaloLayout");
        args.Data.RequestedOperation = spot.Kind == Kind.Part ? DataPackageOperation.Copy : DataPackageOperation.Move;
    }

    // 点阵两侧留出并排插入区，中间是轮播。悬停提示和释放必须命中同一位置。
    private Spot DropSpot(Button button, double x)
    {
        var spot = (Spot)button.Tag;
        double width = button.ActualWidth;
        if (spot.Kind == Kind.Member && x > width / 2) return spot with { At = spot.At + 1 };
        if (button.Parent != ScreenTargets || spot.Kind != Kind.Column) return spot;
        double edge = Math.Min(34, width / 4);
        if (x < edge) return new(Kind.Insert, spot.At);
        if (x > width - edge) return new(Kind.Insert, spot.At + 1);
        return spot;
    }

    private void DragLayout(object sender, DragEventArgs args)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Origin, ViewModel.Editor)) return;
        var button = (Button)sender;
        var target = DropSpot(button, args.GetPosition(button).X);
        args.DragUIOverride.Caption = target.Kind switch
        {
            Kind.Insert => $"并排放到第 {target.At + 1} 列",
            Kind.Member => $"移到组内第 {target.At + 1} 个位置",
            _ => $"加入第 {target.At + 1} 列轮播"
        };
        args.AcceptedOperation = drag.Spot.Kind == Kind.Part ? DataPackageOperation.Copy : DataPackageOperation.Move;
        args.Handled = true;
    }

    private void DropLayout(object sender, DragEventArgs args)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Origin, ViewModel.Editor)) return;
        _drag = null;
        args.Handled = true;
        var button = (Button)sender;
        DropOn(drag.Origin, drag.Spot, DropSpot(button, args.GetPosition(button).X));
    }

    private void DropOn(HaloLayoutEdit source, Spot dragged, Spot target)
    {
        if (dragged.Kind == Kind.Column) source = new(source.Row, dragged.At);
        if (dragged.Kind == Kind.Member) source = source with { Index = dragged.At };
        var add = dragged.Kind == Kind.Part ? (HaloPart?)dragged.At : null;
        PlaceLayout(source, target.Kind, target.At, add, dragged.Kind == Kind.Column);
    }

    private void PlaceLayout(HaloLayoutEdit source, Kind kind, int at, HaloPart? add, bool whole)
    {
        int target = kind == Kind.Member ? ViewModel.Editor.Column : at;
        int? before = kind == Kind.Member ? at : null;
        if (whole && source.Group.Items.Length > 1)
        {
            if (kind == Kind.Insert) ApplyPlacement(source, source.MoveColumn(target));
            else LayoutHelp.Text = "轮播组不能嵌套。整列请拖到加号上，单个组件可直接拖入其他列。";
            return;
        }
        if (whole && target == source.Column && kind == Kind.Column) return;
        var next = source.Place(target, kind == Kind.Insert, ViewModel.DefaultSeconds, add, before);
        ApplyPlacement(source, next);
    }

    private void ApplyPlacement(HaloLayoutEdit source, HaloLayoutEdit next)
    {
        if (ReferenceEquals(next, source))
        {
            LayoutHelp.Text = source.Item.Part == HaloPart.Space ? "留白只能单独放一列。"
                : "这里放不下。可拖入已有列轮播，或先移除一项。留白需独占一列。";
            return;
        }
        _tool = Tool.Inspect;
        ViewModel.EditLayout(next);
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
        var item = ReferenceEquals(sender, ItemAlign) ? edit.Item with { Align = ItemAlign.SelectedIndex }
            : edit.Item with { Format = ItemFormat.SelectedIndex };
        var next = edit.Replace(item);
        if (ReferenceEquals(next, edit))
        {
            // 整行无法让出足够空间时，同步还原下拉框，不产生撤销记录。
            RefreshEditor();
            LayoutHelp.Text = ReferenceEquals(sender, ItemFormat)
                ? $"「{HaloLayout.Label(item.Part)}」采用此格式至少需要 {HaloLayout.Minimum(item)} 格。空间不足，已保留原格式。"
                : "整行放不下，已保留原对齐方式。请先调整列宽。";
            return;
        }
        ViewModel.EditLayout(next);
    }

    private void LayoutAction(object sender, RoutedEventArgs args)
    {
        var vm = ViewModel;
        var edit = vm.Editor;
        switch (((FrameworkElement)sender).Tag)
        {
            case "Add": OpenTool(Tool.Insert, edit.Row.Columns.Length); break;
            case "Join": OpenTool(Tool.Join); break;
            case "Replace": OpenTool(Tool.Replace); break;
            case "Templates": OpenTool(Tool.Templates); break;
            case "Close": OpenTool(Tool.None); break;
            case "Fit" when edit.MaxWidth >= edit.MinWidth:
                vm.EditLayout(edit.Update(edit.Group with { Width = Math.Clamp(edit.Group.Width, edit.MinWidth, edit.MaxWidth) }));
                break;
            case "Undo": _tool = Tool.None; vm.UndoLayout(false); break;
            case "UndoPreset": _tool = Tool.None; vm.UndoLayout(true); break;
            case "Original": vm.RestoreLayout(); break;
            case "Preset" when PresetPicker.SelectedIndex >= 0: vm.UsePreset(PresetPicker.SelectedIndex); break;
            case "Copy": vm.CopyLayout(CopyPicker.SelectedIndex); break;
            case "Left": vm.EditLayout(edit.MoveColumn(edit.Column - 1)); break;
            case "Right": vm.EditLayout(edit.MoveColumn(edit.Column + 2)); break;
            case "Remove": vm.EditLayout(edit.Remove()); break;
            case "Earlier": vm.EditLayout(edit.Place(edit.Column, false, vm.DefaultSeconds, before: edit.Index - 1)); break;
            case "Later": vm.EditLayout(edit.Place(edit.Column, false, vm.DefaultSeconds, before: edit.Index + 2)); break;
            case "Split": ApplyPlacement(edit, edit.Group.Items.Length == 1
                ? edit.Update(edit.Group with { Seconds = 0, Primary = false })
                : edit.Place(edit.Column + 1, true, vm.DefaultSeconds)); break;
            case "Transfer" when Destination.SelectedIndex >= 0:
                ApplyPlacement(edit, edit.Place(_destinations[Destination.SelectedIndex], false, vm.DefaultSeconds)); break;
            case "Primary": vm.EditLayout(edit.Update(edit.Group with { Primary = MainColumn.IsChecked == true })); break;
            case "Alert": vm.EditLayout(edit.Update(edit.Group with { Alert = AlertColumn.IsChecked == true })); break;
            case "Unbind": vm.EditLayout(edit.Replace(edit.Item with { Path = null })); break;
        }
    }
}
