using BetterLyrics.Core.Models.Domain;
using BetterLyrics.WinUI3.Extensions;
using Microsoft.UI.Xaml.Media;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using BetterLyrics.WinUI3.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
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

    private LinearGradientBrush StripBrush(AppColor[] colors)
    {
        // 只更新色值，避免在每个动画帧重新创建一整组 WinUI 对象。
        var stops = _stripBrush.GradientStops;
        if (stops.Count != colors.Length)
        {
            stops.Clear();
            for (var i = 0; i < colors.Length; i++)
                stops.Add(new GradientStop { Offset = i / (double)Math.Max(1, colors.Length - 1) });
        }
        for (var i = 0; i < colors.Length; i++)
            stops[i].Color = ColorExtensions.FromAppColor(colors[i]);
        return _stripBrush;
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

    protected override void BindGeneratedControls() => Bindings?.Update();
    protected override void UnbindGeneratedControls() => Bindings?.StopTracking();
    protected override void OnLoaded() => ViewModel.StartStatusPolling();
    protected override void OnUnloaded() => ViewModel.StopStatusPolling();
}
