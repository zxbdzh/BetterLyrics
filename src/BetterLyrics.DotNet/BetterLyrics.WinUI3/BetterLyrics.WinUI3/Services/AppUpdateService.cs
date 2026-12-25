using BetterLyrics.Core.Constants;
using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.Core.Interfaces.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Services.Store;

namespace BetterLyrics.WinUI3.Services;

/// <summary>
/// Singleton Service
/// </summary>
public partial class AppUpdateService : ObservableObject, IAppUpdateService, IDisposable
{
    private readonly IAppUIThreadProvider _appUIThreadProvider;
    private readonly ILocalizationService _localizationService;
    private readonly ISettingsService _settingsService;
    private readonly StoreContext? _storeContext;
    public HaloUpdateController? Halo { get; }
    private CancellationTokenSource? _cts;

    [ObservableProperty] public partial AppUpdateStatus AppUpdateStatus { get; set; } = AppUpdateStatus.ErrorOccured;

    [ObservableProperty] public partial string LatestVersion { get; set; } = "-";

    public AppUpdateService(
        ILocalizationService localizationService,
        ISettingsService settingsService,
        IAppUIThreadProvider appUIThreadProvider)
    {
        _localizationService = localizationService;
        _settingsService = settingsService;
        _appUIThreadProvider = appUIThreadProvider;
        Halo = HaloUpdateController.Create(settingsService.AppSettings.GeneralSettings);
        if (Halo == null) _storeContext = StoreContext.GetDefault();
    }

    internal static bool NotifyHalo(string title, string detail, string section)
    {
        try
        {
            AppNotificationManager.Default.Show(new AppNotificationBuilder()
                .AddText(title).AddText(detail)
                .AddButton(new AppNotificationButton(section == "About" ? "查看更新" : "打开花再设置")
                    .SetInvokeUri(new Uri($"betterlyrics://settings/{section}")))
                .BuildNotification());
            return true;
        }
        catch (Exception) { return false; } // 禁用系统通知不能中断设备联动和自动检查。
    }
    public void StartDailyCheck()
    {
        if (Halo != null)
        {
            _ = Task.Run(HaloPixelBar.HaloHerdr.UpdateInstalled);
            _appUIThreadProvider.Execute(() =>
            {
                Halo.ReadUpgrade(Windows.ApplicationModel.Package.Current.InstalledLocation.Path);
                if (Halo.UpgradeMessage is { Length: > 0 } message)
                {
                    try
                    {
                        var content = Halo.Notes.Length > 120 ? Halo.Notes[..120] + "…" : Halo.Notes;
                        AppNotificationManager.Default.Show(new AppNotificationBuilder()
                            .AddText(message).AddText(content.Length > 0 ? content : "安装成功").BuildNotification());
                    }
                    catch (Exception) { /* 系统通知不可用时，“关于”页仍可查看。 */ }
                }
                _ = Halo.StartAsync();
            });
            return;
        }
        StopDailyCheck();
        _cts = new CancellationTokenSource();

        _ = Task.Run(() => CheckUpdatePeriodicallyAsync(_cts.Token));
    }

    public async Task UpdateAvailabilityAsync()
    {
        if (Halo != null)
        {
            await Halo.CheckAsync();
            return;
        }
        await Task.Delay(Time.WaitingDuration);

        var appUpdateStatus = AppUpdateStatus.ErrorOccured;
        var latestVersion = "-";

#if DEBUG
#else
            try
            {
                var packages = await _storeContext!.GetAppAndOptionalStorePackageUpdatesAsync();
                if (packages != null && packages.Count > 0)
                {
                    appUpdateStatus = AppUpdateStatus.NewAvailable;
                    var version = packages[0].Package.Id.Version;
                    latestVersion = $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
                }
                else
                {
                    appUpdateStatus = AppUpdateStatus.UpToDate;
                }
            }
            catch (Exception)
            {
            }
#endif

        if (appUpdateStatus == AppUpdateStatus.NewAvailable)
        {
            var notification = new AppNotificationBuilder()
                .AddText(_localizationService.GetLocalizedString("AppUpdateServiceUpdateAvailable"))
                .AddText($"{_localizationService.GetLocalizedString("AppUpdateAvailable/Title")}")
                .AddButton(new AppNotificationButton(
                        _localizationService.GetLocalizedString("AppUpdateStoreButton/Content"))
                    .SetInvokeUri(new Uri(Link.StorePage))
                )
                .BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }

        _settingsService.AppSettings.GeneralSettings.LastAppUpateCheckDateTime = DateTime.Now;

        _appUIThreadProvider.Execute(() =>
        {
            AppUpdateStatus = appUpdateStatus;
            LatestVersion = latestVersion;
        });
    }

    public void Dispose()
    {
        StopDailyCheck();
        // 此单例随应用容器释放，关闭设置页或缩到托盘不会触发安装。
        Halo?.OnExit();
        Halo?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void StopDailyCheck()
    {
        if (_cts != null && !_cts.IsCancellationRequested)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
    }

    private async Task CheckUpdatePeriodicallyAsync(CancellationToken token)
    {
        await UpdateAvailabilityAsync();

        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));

        try
        {
            while (await timer.WaitForNextTickAsync(token)) await UpdateAvailabilityAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }
}