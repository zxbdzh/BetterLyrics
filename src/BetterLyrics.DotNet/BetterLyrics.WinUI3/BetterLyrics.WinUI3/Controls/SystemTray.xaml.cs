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
        var actions = Ioc.Default.GetRequiredService<HaloPixelBarService>().ClockActions;
        ClockMenu.Visibility = actions.Visible ? Visibility.Visible : Visibility.Collapsed;
        NextPageItem.IsEnabled = actions.Next;
        PinPageItem.IsEnabled = actions.Pin;
        AutoPageItem.IsEnabled = actions.Auto;
        ResumeScreenItem.Visibility = actions.Resume ? Visibility.Visible : Visibility.Collapsed;
        ClockMenu.IsEnabled = actions.Next || actions.Pin || actions.Auto || actions.Resume;
    }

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