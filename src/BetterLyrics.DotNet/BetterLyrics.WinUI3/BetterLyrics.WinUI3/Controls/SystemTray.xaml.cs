using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.ViewModels;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Linq;
using Windows.UI.ViewManagement;

namespace BetterLyrics.WinUI3.Controls;

public sealed partial class SystemTray : UserControl
{
    private readonly UISettings _uiSettings;
    private object? _screenConnection;
    private object? _clockKey;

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
        // 先记住打开菜单时的连接。随后即便断开又重连，也不能把旧菜单操作交给新设备。
        _screenConnection = halo.ConnectionId;
        var actions = halo.ClockActions;
        _clockKey = actions.Key;
        ClockGroupMenu.Items.Clear();
        ClockMenu.Text = "花再时钟页";
        if (actions.Row is { } row)
        {
            var connection = _screenConnection;
            for (int i = 0; i < row.Columns.Length; i++)
            {
                var group = row.Columns[i];
                if (group.Seconds == 0) continue;
                int column = i;
                string title = $"第 {i + 1} 列 · " + string.Join(" / ", group.Items.Take(2).Select(item => HaloLayout.Label(item.Part)));
                var choice = new ToggleMenuFlyoutItem { Text = title, IsChecked = actions.Target == i };
                if (choice.IsChecked) ClockMenu.Text = "花再 · " + title;
                choice.Click += (_, _) => halo.RunClockAction(connection, HaloClockAction.Next, actions.Key, column);
                ClockGroupMenu.Items.Add(choice);
            }
        }
        ClockGroupMenu.Visibility = ClockGroupMenu.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var quick = halo.QuickActions;
        HaloStatusItem.Text = halo.TrayStatus;
        SetAction(PauseHaloItem, quick.Pause);
        SetAction(FollowHaloItem, quick.Follow);
        SetAction(LightHaloItem, quick.Light);
        SetAction(BeatHaloItem, quick.Beat);
        if (actions.Row == null) ClockMenu.Text = "花再音响";
        var ended = halo.Desk.Completion(System.DateTime.Now, System.Environment.TickCount64);
        TimerDoneItem.Text = $"倒计时已结束 · {ended:MM/dd HH:mm}（点此清除）";
        TimerDoneItem.Visibility = ended != null ? Visibility.Visible : Visibility.Collapsed;
        ClockMenu.Visibility = halo.TakeoverEnabled || ended != null || actions.Visible ? Visibility.Visible : Visibility.Collapsed;
        NextPageItem.IsEnabled = actions.Next;
        PinPageItem.IsEnabled = actions.Pin;
        AutoPageItem.IsEnabled = actions.Auto;
        var screenAction = halo.ScreenAction;
        ResumeScreenItem.Text = screenAction ?? "";
        ResumeScreenItem.Visibility = actions.Resume && screenAction != null ? Visibility.Visible : Visibility.Collapsed;
        var pages = actions.Next || actions.Pin || actions.Auto ? Visibility.Visible : Visibility.Collapsed;
        NextPageItem.Visibility = PinPageItem.Visibility = AutoPageItem.Visibility = pages;
    }

    private static void SetAction(MenuFlyoutItem item, string? action)
    {
        item.Text = action ?? "";
        item.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenHaloSettings(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigationService.OpenSettingsWindowCommand.Execute(null);
        Ioc.Default.GetRequiredService<SettingsPageViewModel>().NavigateToSection(BetterLyrics.Core.Enums.SettingsSection.HaloPixelBar);
    }

    private void DismissHaloTimer(object sender, RoutedEventArgs e) =>
        Ioc.Default.GetRequiredService<HaloPixelBarService>().Desk.Completion(System.DateTime.Now, System.Environment.TickCount64, true);

    private void OnClockClick(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, PauseHaloItem) || ReferenceEquals(sender, FollowHaloItem) ||
            ReferenceEquals(sender, LightHaloItem) || ReferenceEquals(sender, BeatHaloItem))
        {
            Ioc.Default.GetRequiredService<HaloPixelBarService>().RunQuickAction(_screenConnection, ((MenuFlyoutItem)sender).Text);
            return;
        }
        if (ReferenceEquals(sender, ResumeScreenItem))
        {
            Ioc.Default.GetRequiredService<HaloPixelBarService>().RunScreenAction(_screenConnection, ResumeScreenItem.Text);
            return;
        }
        if (sender is MenuFlyoutItem { Tag: string name } && System.Enum.TryParse<HaloClockAction>(name, out var action))
            Ioc.Default.GetRequiredService<HaloPixelBarService>().RunClockAction(_screenConnection, action, _clockKey);
    }

    private void TrayIcon_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.UpdateSystemTrayIcon();
    }
}