using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloUpdates;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Storage;

namespace BetterLyrics.WinUI3.Services;

// 在应用 UI 线程创建和更新状态。关闭设置页不影响下载，退出应用才释放。
public sealed partial class HaloUpdateController : ObservableObject, IDisposable
{
    private readonly Version _current;
    private readonly string _folder;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _operation;
    private HaloRelease? _release;
    private string? _verified;
    private bool _started;
    private bool _auto;
    private Version? _failedVersion;
    private bool _notifyFailure;

    public GeneralSettings Settings { get; }
    [ObservableProperty] public partial string Status { get; private set; } = "尚未检查";
    [NotifyPropertyChangedFor(nameof(HasNotes))]
    [ObservableProperty] public partial string Notes { get; private set; } = "";
    [NotifyPropertyChangedFor(nameof(Indeterminate))]
    [ObservableProperty] public partial double Progress { get; private set; }
    [ObservableProperty] public partial bool Busy { get; private set; }
    [ObservableProperty] public partial bool CanDownload { get; private set; }
    [ObservableProperty] public partial bool Ready { get; private set; }
    public bool HasNotes => Notes.Length > 0;
    public bool Indeterminate => Progress is 0 or 100;
    public string SourceHint => Settings.HaloUpdateSource switch
    {
        1 => "只从 GitHub 下载安装包",
        2 => "优先使用指定镜像，失败后改用 GitHub",
        _ => "从 GitHub 和镜像中选择较快的线路"
    };
    public bool Custom => Settings.HaloUpdateSource == 2;

    internal static HaloUpdateController? Create(GeneralSettings settings)
    {
        try
        {
            var package = Package.Current;
            var id = package.Id;
            if (package.IsDevelopmentMode || package.SignatureKind == PackageSignatureKind.Store ||
                id.Name != HaloRelease.Package || id.Publisher != HaloRelease.Publisher ||
                id.Architecture != Windows.System.ProcessorArchitecture.X64) return null;
            var v = id.Version;
            return new(settings, new(v.Major, v.Minor, v.Build, v.Revision),
                Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "HaloUpdates"),
                new HttpClient(new HttpClientHandler { UseCookies = false }));
        }
        catch (InvalidOperationException) { return null; } // 未打包运行
    }

    internal HaloUpdateController(GeneralSettings settings, Version current, string folder, HttpClient http)
    {
        Settings = settings;
        _current = current;
        _folder = folder;
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BetterLyrics-Halo/" + current);
        _http.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        Settings.PropertyChanged += SettingsChanged;
        (_failedVersion, _notifyFailure) = HaloUpgradeNotice.ReadFailure(FailurePath, current);
        if (_failedVersion != null) Status = $"{_failedVersion} 安装未成功，可手动检查更新后重试";
    }

    [ObservableProperty] public partial string UpgradeMessage { get; private set; } = "";

    internal void ReadUpgrade(string? installedPath)
    {
        var notes = HaloUpgradeNotice.FirstRun(_folder, _current, installedPath);
        // 旧版首次运行记录和更新失败标记可能并存，优先展示需要用户处理的失败。
        if (notes == null || _failedVersion != null) return;
        UpgradeMessage = $"已更新到花再版 {_current}";
        _installedNotes = Notes = notes;
    }

    private string _installedNotes = "";
    private string FailurePath => Path.Combine(_folder, "failed");

    private void SettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.HaloUpdateSource))
        {
            OnPropertyChanged(nameof(Custom));
            OnPropertyChanged(nameof(SourceHint));
        }
        if (e.PropertyName == nameof(Settings.HaloInstallOnExit) && Ready) ShowReady();
        if (e.PropertyName == nameof(Settings.HaloAutoCheck))
        {
            if (Settings.HaloAutoCheck && _started && !Busy) _ = CheckAsync(true);
            else if (_auto) Cancel();
        }
        if (e.PropertyName == nameof(Settings.HaloAutoDownload) && !Settings.HaloAutoDownload && _auto && _release != null)
            Cancel();
    }

    internal async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        var token = _stop.Token;
        if (_notifyFailure && _failedVersion != null && AppUpdateService.NotifyHalo(
            $"花再版 {_failedVersion} 安装未成功", "可在「关于」中检查更新后重试。", "About"))
        {
            // 只追加提醒标记，即使中途退出也不截断原来的失败版本号。
            try { await File.AppendAllTextAsync(FailurePath, "\nnotified"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (token.IsCancellationRequested) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(8));
        try
        {
            do
            {
                if (Settings.HaloAutoCheck) await CheckAsync(true);
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public Task CheckAsync(bool automatic = false) => RunAsync(automatic, true);
    public Task DownloadAsync() => RunAsync(false, false);
    public void Cancel() => _operation?.Cancel();

    private async Task RunAsync(bool automatic, bool check)
    {
        if (Busy || _stop.IsCancellationRequested || (!check && !CanDownload)) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _operation = operation;
        var token = operation.Token;
        _auto = automatic;
        Busy = true;
        CanDownload = false;
        Progress = 0;
        try
        {
            if (check)
            {
                Status = "正在检查花再版更新…";
                var latest = await HaloRelease.FindAsync(_http, _current, token);
                token.ThrowIfCancellationRequested();
                Settings.LastAppUpateCheckDateTime = DateTime.Now;
                // API 和订阅中的说明格式不同，同一份已验包不应因此丢失安装安排。
                if (latest?.Version != _release?.Version || latest?.Sha256 != _release?.Sha256)
                {
                    Ready = false;
                    _verified = null;
                }
                _release = latest;
                Notes = latest?.Notes.Trim() ?? _installedNotes;
                if (latest == null)
                {
                    Status = "已是最新花再版";
                    if (_failedVersion == null && File.Exists(FailurePath)) File.Delete(FailurePath);
                    ClearOldPackages(null);
                    return;
                }
                if (Ready) { ShowReady(); return; }
                if (HaloUpgradeNotice.BlockAutomaticRetry(_failedVersion, latest.Version, automatic))
                {
                    Status = $"{latest.Version} 上次安装未成功，可手动重试";
                    return;
                }
                Status = $"发现花再版 {latest.Version}";
                if (!Settings.HaloAutoDownload) return;
            }

            var release = _release!;
            Status = Settings.HaloUpdateSource == 0 ? "正在选择下载线路…" : "正在连接下载源…";
            var mode = Settings.HaloUpdateSource;
            var mirror = Settings.HaloUpdateMirror;
            // 网络读写与整包校验离开 UI 线程，只投递节流后的进度。
            IProgress<(string Host, double Percent)> progress = new Progress<(string Host, double Percent)>(value =>
            {
                if (_operation != operation || token.IsCancellationRequested) return;
                Progress = value.Percent;
                Status = $"{release.Version} · {value.Host} · {value.Percent:F0}%";
            });
            var path = await Task.Run(() => new HaloDownload(_http).FetchAsync(release, _folder, mode, mirror,
                (host, percent) => progress.Report((host, percent)), token), token);
            Status = "正在校验安装包和签名…";
            await HaloInstaller.VerifyAsync(release, path, token);
            token.ThrowIfCancellationRequested();
            if (File.Exists(FailurePath)) File.Delete(FailurePath);
            _failedVersion = null;
            _verified = path;
            Ready = true;
            ShowReady();
            ClearOldPackages(path);
        }
        catch (OperationCanceledException) { Status = token.IsCancellationRequested ? "已停止，下载进度已保留" : "连接超时，请重试"; }
        catch (Exception e)
        {
            Status = e switch
            {
                InvalidDataException => e.Message,
                ArgumentException when Custom => "请填写有效的 HTTPS 镜像前缀",
                HttpRequestException => "暂时无法连接 GitHub，请稍后重试",
                _ => "更新失败，请检查网络、可用空间和系统安装权限"
            };
        }
        finally
        {
            _operation = null;
            Busy = false;
            CanDownload = _release != null && !Ready;
        }
    }

    private void ShowReady() => Status = Settings.HaloInstallOnExit
        ? $"{_release!.Version} 已验证，退出 BetterLyrics 后自动安装"
        : $"{_release!.Version} 已验证，开启「退出时安装」即可安排更新";

    private void ClearOldPackages(string? keep)
    {
        try
        {
            if (!Directory.Exists(_folder)) return;
            foreach (var path in Directory.EnumerateFiles(_folder, "*.msix"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (path != keep && name.Length == 64 && System.Linq.Enumerable.All(name, Uri.IsHexDigit)) File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal void OnExit()
    {
        if (!Settings.HaloInstallOnExit || !Ready || _verified == null || _release == null) return;
        try
        {
            HaloUpgradeNotice.Remember(_folder, _release);
            using var child = HaloInstaller.Start(_release, _verified, true);
            _verified = null;
        }
        catch (Exception)
        {
            try { File.WriteAllText(FailurePath, _release.Version.ToString()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        Settings.PropertyChanged -= SettingsChanged;
        _stop.Cancel();
        _stop.Dispose();
        _http.Dispose();
    }
}
