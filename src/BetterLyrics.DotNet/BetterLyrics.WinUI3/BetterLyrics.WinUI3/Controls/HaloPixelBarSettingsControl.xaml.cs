using BetterLyrics.Core.Models.Domain;
using BetterLyrics.WinUI3.Extensions;
using Microsoft.UI.Xaml.Media;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using BetterLyrics.WinUI3.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BetterLyrics.WinUI3.Controls;

public sealed partial class HaloPixelBarSettingsControl : BaseUserControl
{
    public HaloPixelBarSettingsControlViewModel ViewModel =>
        (HaloPixelBarSettingsControlViewModel)DataContext;

    public HaloPixelBarSettingsControl()
    {
        InitializeComponent();
        DataContext = Ioc.Default.GetRequiredService<HaloPixelBarSettingsControlViewModel>();
    }

    private string Caption(string name, string value) => name + "：" + value;
    private double ActiveScene(int scene, string index) => scene.ToString() == index ? 1 : 0;

    private void SelectClip(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is HaloTrialClip clip) ViewModel.PickClipCommand.Execute(clip.Index.ToString());
    }

    private void ResizeWorkspace(object sender, SizeChangedEventArgs args)
    {
        // 取设置区本身的宽度，侧栏或小窗切换不重建模拟器。
        ArrangeWorkspace(args.NewSize.Width);
    }

    private bool _compactEditor, _editorZoom, _consoleZoom;

    private void ArrangeWorkspace(double width)
    {
        if (ViewModel.ViewingSources || width <= 0) return;
        // 窄窗编辑优先给点阵留空间；临时查看数据来源不重置手动缩放。
        if (ViewModel.EditingLayout && _compactEditor != (width < 610))
            _editorZoom = _compactEditor = width < 610;
        SetZoom(ViewModel.EditingLayout ? _editorZoom : _consoleZoom);
        bool wide = width >= 790 && ViewModel.NormalView;
        SideWidth.Width = new(wide ? Math.Max(324, width / 3) : 0);
        Workspace.ColumnSpacing = wide ? 20 : 0;
        Grid.SetColumn(Options, wide ? 1 : 0);
        Grid.SetRow(Options, wide ? 0 : 1);
        Options.Padding = wide ? new(20, 0, 0, 0) : new(0, 8, 0, 0);
        Options.BorderThickness = wide ? new(1, 0, 0, 0) : new(0);
        ClipHeader.Visibility = ClipRows.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        ShortClips.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScrollPreview(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (ViewModel.ViewingSources) { MiniPreview.Visibility = Visibility.Collapsed; return; }
        var bottom = Speaker.TransformToVisual(TrialPanel).TransformPoint(new(0, Speaker.ActualHeight)).Y;
        MiniPreview.Visibility = ContentScroll.VerticalOffset > bottom + 14 ? Visibility.Visible : Visibility.Collapsed;
    }

    private double _editorOffset;
    private void WorkspaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ViewModel.ChangeText)) ReviewScroll.ChangeView(null, 0, null, true);
        if (args.PropertyName == nameof(ViewModel.PendingText)) PendingScroll.ChangeView(null, 0, null, true);
        if (args.PropertyName == nameof(ViewModel.ConfirmText)) ConfirmScroll.ChangeView(null, 0, null, true);
        if (args.PropertyName != nameof(ViewModel.WorkspaceIndex)) return;
        if (ViewModel.ViewingSources && ViewModel.Editor != null) _editorOffset = ContentScroll.VerticalOffset;
        if (ViewModel.NormalView) _editorOffset = 0;
        ArrangeWorkspace(Workspace.ActualWidth);
        SourceDetail.Visibility = Visibility.Collapsed;
        if (ViewModel.NormalView) _tool = Tool.None;
        MiniPreview.Visibility = Visibility.Collapsed;
        // 返回时等组件属性面板恢复尺寸后再定位，不能按较短的数据来源页截断偏移。
        if (ViewModel.EditingLayout && _editorOffset > 0)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ViewModel.EditingLayout) return;
                ContentScroll.UpdateLayout();
                ContentScroll.ChangeView(null, _editorOffset, null, true);
            });
        else ContentScroll.ChangeView(null, 0, null, true);
        _drag = null;
    }

    private void ResizeSourceRow(object sender, SizeChangedEventArgs args)
    {
        // 设置窗可能有侧栏，按表格实际宽度把场景排到状态下方。
        var row = (Grid)sender;
        bool compact = args.NewSize.Width < 610;
        var status = (FrameworkElement)row.Children[1];
        Grid.SetColumnSpan(status, compact ? 2 : 1);
        if (status == StatusHeader)
        {
            StatusHeader.Text = compact ? "状态 / 使用场景" : "当前状态";
            UsageHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        // 只有窄窗需要跨两行。宽窗四个单元格共用一行，避免名称和操作单独撑高。
        Grid.SetRowSpan((FrameworkElement)row.Children[0], compact ? 2 : 1);
        Grid.SetRowSpan((FrameworkElement)row.Children[3], compact ? 2 : 1);
        var usage = (TextBlock)row.Children[2];
        Grid.SetRow(usage, compact ? 1 : 0);
        Grid.SetColumn(usage, compact ? 1 : 2);
        Grid.SetColumnSpan(usage, compact ? 2 : 1);
    }

    private void ShowSource(object sender, RoutedEventArgs args)
    {
        var vm = ViewModel;
        var button = (Button)sender;
        var source = button.DataContext is HaloSourceRow row ? row.Source : button == ItemSourceLink
            ? HaloLayout.Source(vm.Editor.Item.Part) : HaloSource.Herdr;
        vm.WorkspaceIndex = 2;
        if (source == HaloSource.External && !vm.HasFileSlots)
        {
            vm.WorkspaceIndex = 1;
            OpenTool(Tool.Insert, vm.Editor.Row.Columns.Length);
            return;
        }
        var panel = source switch
        {
            HaloSource.Herdr => HerdrSource,
            HaloSource.Hardware => HardwareSource,
            HaloSource.Weather => WeatherSource,
            HaloSource.External => FileSource,
            HaloSource.Personal => PersonalSource,
            HaloSource.Agenda => AgendaSource,
            _ => null
        };
        if (panel == null) return;
        foreach (var child in SourceDetail.Children)
            if (child is StackPanel) child.Visibility = child == panel ? Visibility.Visible : Visibility.Collapsed;
        SourceHeading.Text = Array.Find(vm.SourceRows, r => r.Source == source)!.Name;
        SourceDetail.Visibility = Visibility.Visible;
        // 先计算展开后的滚动范围，否则小窗首次点击会按折叠时的高度定位。
        ContentScroll.UpdateLayout();
        SourceDetail.StartBringIntoView();
    }

    private void CloseSource(object sender, RoutedEventArgs args) => SourceDetail.Visibility = Visibility.Collapsed;

    private void ZoomScreen(object sender, RoutedEventArgs e)
    {
        if (ViewModel.EditingLayout) _editorZoom = !_editorZoom;
        else _consoleZoom = !_consoleZoom;
        SetZoom(ViewModel.EditingLayout ? _editorZoom : _consoleZoom);
    }

    private void SetZoom(bool zoom)
    {
        if (zoom == (Grilles.Visibility == Visibility.Collapsed)) return;
        Grilles.Visibility = zoom ? Visibility.Collapsed : Visibility.Visible;
        Matrix.Width = zoom ? 1006 : 626;
        Matrix.Height = zoom ? 134 : 86;
        Enclosure.Height = zoom ? 186 : 166;
        Enclosure.CornerRadius = new(zoom ? 9 : 26);
        // 文字和点击层同缩放，放大后仍按 32 格定位。
        ScreenSurface.Width = zoom ? 992 : 608;
        ScreenSurface.Height = ScreenSurface.Width / 8;
        TrialFallback.FontSize = zoom ? 50 : 31;
        EditorZoom.Content = zoom ? "还原屏幕" : "放大屏幕";
    }

    private long _press, _miniPress;
    private void ComparePressed(DependencyObject sender, DependencyProperty property) =>
        ViewModel.Comparing = Compare.IsPressed || MiniCompare.IsPressed;

    private void ClearAnniversary(object sender, RoutedEventArgs e) => ViewModel.EventDate = null;
    private readonly LinearGradientBrush _stripBrush = new() { StartPoint = new(0, 0.5), EndPoint = new(1, 0.5) };

    private readonly LinearGradientBrush _deviceBrush = new() { StartPoint = new(0, 0.5), EndPoint = new(1, 0.5) };
    private LinearGradientBrush DeviceBrush(AppColor[] colors) => PaintBrush(_deviceBrush, colors);
    private readonly LinearGradientBrush _signalBrush = new() { StartPoint = new(0, 0.5), EndPoint = new(1, 0.5) };
    private LinearGradientBrush SignalBrush(AppColor[] colors) => PaintBrush(_signalBrush, colors);
    private LinearGradientBrush StripBrush(AppColor[] colors) => PaintBrush(_stripBrush, colors);
    private static LinearGradientBrush PaintBrush(LinearGradientBrush brush, AppColor[] colors)
    {
        // 只更新色值，避免在每个动画帧重新创建一整组 WinUI 对象。
        var stops = brush.GradientStops;
        if (stops.Count != colors.Length)
        {
            stops.Clear();
            for (var i = 0; i < colors.Length; i++)
                stops.Add(new GradientStop { Offset = i / (double)Math.Max(1, colors.Length - 1) });
        }
        for (var i = 0; i < colors.Length; i++)
            stops[i].Color = ColorExtensions.FromAppColor(colors[i]);
        return brush;
    }
    private WriteableBitmap? _previewBitmap, _trialBitmap;

    private WriteableBitmap? RenderPreview(HaloScreenFrame frame) => DrawScreen(frame, ref _previewBitmap, PreviewFallback);
    private WriteableBitmap? RenderTrial(HaloScreenFrame frame) => DrawScreen(frame, ref _trialBitmap, TrialFallback);

    private static WriteableBitmap? DrawScreen(HaloScreenFrame frame, ref WriteableBitmap? bitmap, TextBlock fallback)
    {
        try
        {
            bitmap ??= new WriteableBitmap(HaloScreenFrame.Width * 4, HaloScreenFrame.Height * 4);
            HaloMatrixRenderer.Draw(bitmap, frame);
            fallback.Visibility = Visibility.Collapsed;
            return bitmap;
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // 图形设备暂不可用时仍保留本帧的文字和对齐方式，不展示上一帧。
            Debug.WriteLine(error);
            fallback.TextAlignment = frame.Layout switch
            {
                Protocol.Layout.Right => TextAlignment.Right,
                Protocol.Layout.Center => TextAlignment.Center,
                _ => TextAlignment.Left
            };
            fallback.Visibility = Visibility.Visible;
            return null;
        }
    }

    private readonly List<(int X, int Y)> _path = [];
    private uint? _pointer;
    private WriteableBitmap? _board;
    private WriteableBitmap? DrawBoard(HaloScreenFrame frame, bool ghost, string action)
    {
        if (frame.Pixels == null || !ViewModel.IsAnimation) return null;
        try
        {
            _board ??= new(1024, 128);
            HaloMatrixRenderer.Draw(_board, frame, ViewModel.Neighbor(-1), ViewModel.Neighbor(1));
            return _board;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _board = null;
            ViewModel.StudioHint = "画布暂不可用，已保留作品。";
            return null;
        }
    }

    private (int X, int Y) BoardPoint(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(ArtBoard).Position;
        return (Math.Clamp((int)(256 * p.X / ArtBoard.ActualWidth), 0, 255),
            Math.Clamp((int)(32 * p.Y / ArtBoard.ActualHeight), 0, 31));
    }

    private void StartPaint(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(ArtBoard);
        if (_pointer != null || _board == null || (!point.Properties.IsLeftButtonPressed &&
            !(point.IsInContact && e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)) || !ViewModel.StartStroke()) return;
        if (!ArtBoard.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        _path.Clear();
        TracePaint(sender, e);
    }

    private void TracePaint(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        e.Handled = true;
        var cell = BoardPoint(e);
        if (_path.Count > 0 && _path[^1] == cell) return;
        if (_path.Count >= 8192) return;
        _path.Add(cell);
        var point = new Windows.Foundation.Point(cell.X + 0.5, cell.Y + 0.5);
        if (ViewModel.BrushIndex >= 2 && InkTrace.Points.Count > 1) InkTrace.Points.RemoveAt(1);
        InkTrace.Points.Add(point);
    }

    private void FinishPaint(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        TracePaint(sender, e);
        _pointer = null;
        ArtBoard.ReleasePointerCapture(e.Pointer);
        InkTrace.Points.Clear();
        ViewModel.EndStroke(_path);
        _path.Clear();
    }

    private void CancelPaint(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        _pointer = null;
        _path.Clear();
        InkTrace.Points.Clear();
    }

    protected override void BindGeneratedControls() => Bindings?.Update();
    protected override void UnbindGeneratedControls() => Bindings?.StopTracking();
    protected override void OnLoaded()
    {
        // 使用按钮自身的按压状态，键盘、触摸、移出和取消都能正确结束对比。
        _press = Compare.RegisterPropertyChangedCallback(Button.IsPressedProperty, ComparePressed);
        _miniPress = MiniCompare.RegisterPropertyChangedCallback(Button.IsPressedProperty, ComparePressed);
        ViewModel.PropertyChanged += WorkspaceChanged;
        ViewModel.LayoutChanged += RefreshEditor;
        ViewModel.StartStatusPolling();
    }
    protected override void OnUnloaded()
    {
        Compare.UnregisterPropertyChangedCallback(Button.IsPressedProperty, _press);
        MiniCompare.UnregisterPropertyChangedCallback(Button.IsPressedProperty, _miniPress);
        _pointer = null;
        _path.Clear();
        InkTrace.Points.Clear();
        _board = null;
        ViewModel.PropertyChanged -= WorkspaceChanged;
        ViewModel.LayoutChanged -= RefreshEditor;
        _drag = null;
        ViewModel.StopStatusPolling();
    }
}
