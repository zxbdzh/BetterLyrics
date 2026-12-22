using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.ViewModels;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace BetterLyrics.WinUI3.Controls;

public sealed partial class SystemTray : UserControl
{
    private readonly UISettings _uiSettings;

    private readonly IAppUIThreadProvider _appUiThreadProvider = Ioc.Default.GetRequiredService<IAppUIThreadProvider>();

    public SystemTrayViewModel ViewModel => (SystemTrayViewModel)DataContext;


    public SystemTray()
    {
        InitializeComponent();
        DataContext = Ioc.Default.GetRequiredService<SystemTrayViewModel>();

        _uiSettings = new UISettings();
        _uiSettings.ColorValuesChanged += UiSettings_ColorValuesChanged;
    }

    private void UiSettings_ColorValuesChanged(UISettings sender, object args)
    {
        _appUiThreadProvider.Execute(() =>
        {
            ViewModel.UpdateSystemTrayIcon();
        });
    }

    private void OnTrayOpening(object sender, object args)
    {
        var halo = Ioc.Default.GetRequiredService<HaloPixelBarService>();
        var actions = halo.ClockActions;
        var ended = halo.Desk.Completion(System.DateTime.Now, System.Environment.TickCount64);
        TimerDoneItem.Text = $"倒计时已结束 · {ended:MM/dd HH:mm}（点此清除）";
        TimerDoneItem.Visibility = ended != null ? Visibility.Visible : Visibility.Collapsed;
        ClockMenu.Visibility = ended != null || actions.Visible ? Visibility.Visible : Visibility.Collapsed;
        NextPageItem.IsEnabled = actions.Next;
        PinPageItem.IsEnabled = actions.Pin;
        AutoPageItem.IsEnabled = actions.Auto;
        ResumeScreenItem.Visibility = actions.Resume ? Visibility.Visible : Visibility.Collapsed;
        ClockMenu.IsEnabled = ended != null || actions.Next || actions.Pin || actions.Auto || actions.Resume;
    }

    private void DismissHaloTimer(object sender, RoutedEventArgs e) =>
        Ioc.Default.GetRequiredService<HaloPixelBarService>().Desk.Completion(System.DateTime.Now, System.Environment.TickCount64, true);

    private void OnClockClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string name } && System.Enum.TryParse<HaloClockAction>(name, out var action))
            Ioc.Default.GetRequiredService<HaloPixelBarService>().RunClockAction(action);
    }

    private void TrayIcon_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.UpdateSystemTrayIcon();
    }
}