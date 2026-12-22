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

    private void PageMoved(Microsoft.UI.Xaml.Controls.ListViewBase sender,
        Microsoft.UI.Xaml.Controls.DragItemsCompletedEventArgs args) => ViewModel.CommitOrder();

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
    private WriteableBitmap? _previewBitmap;

    private WriteableBitmap? RenderPreview(HaloScreenFrame frame)
    {
        try
        {
            _previewBitmap ??= new WriteableBitmap(HaloScreenFrame.Width * 4, HaloScreenFrame.Height * 4);
            HaloMatrixRenderer.Draw(_previewBitmap, frame);
            PreviewFallback.Visibility = Visibility.Collapsed;
            return _previewBitmap;
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // 图形设备暂不可用时仍保留本帧的文字和对齐方式，不展示上一帧。
            Debug.WriteLine(error);
            PreviewFallback.TextAlignment = frame.Layout switch
            {
                Protocol.Layout.Right => TextAlignment.Right,
                Protocol.Layout.Center => TextAlignment.Center,
                _ => TextAlignment.Left
            };
            PreviewFallback.Visibility = Visibility.Visible;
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
    protected override void OnLoaded() => ViewModel.StartStatusPolling();
    protected override void OnUnloaded()
    {
        _pointer = null;
        _path.Clear();
        InkTrace.Points.Clear();
        _board = null;
        ViewModel.StopStatusPolling();
    }
}
