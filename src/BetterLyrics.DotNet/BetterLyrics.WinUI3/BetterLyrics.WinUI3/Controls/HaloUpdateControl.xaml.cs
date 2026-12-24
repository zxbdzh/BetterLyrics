using BetterLyrics.WinUI3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BetterLyrics.WinUI3.Controls;

public sealed partial class HaloUpdateControl : UserControl
{
    public HaloUpdateControl() => InitializeComponent();

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is HaloUpdateController updates) _ = updates.CheckAsync();
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is HaloUpdateController updates) _ = updates.DownloadAsync();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => (DataContext as HaloUpdateController)?.Cancel();
}
