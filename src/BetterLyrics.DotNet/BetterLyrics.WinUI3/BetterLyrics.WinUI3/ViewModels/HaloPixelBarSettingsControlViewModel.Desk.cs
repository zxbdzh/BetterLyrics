using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using CommunityToolkit.Mvvm.DependencyInjection;
using System.IO;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    private HaloDesk Desk => _haloPixelBarService.Desk;
    [ObservableProperty] public partial bool DayDesk { get; set; }
    [ObservableProperty] public partial bool NightDesk { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 25;
    [ObservableProperty] public partial int TimerSeconds { get; set; }
    [ObservableProperty] public partial string TimerStatus { get; set; } = "未计时";
    [ObservableProperty] public partial string TimerAction { get; set; } = "暂停";
    [ObservableProperty] public partial bool TimerActive { get; set; }
    [ObservableProperty] public partial bool CanStartTimer { get; set; } = true;
    private readonly HaloDesk _previewDesk = new(new());
    private readonly HaloDesktopStatus _previewDesktop = new();
    private string _liveSource = "";
    [ObservableProperty] public partial bool CanRefreshWeather { get; set; }
    [ObservableProperty] public partial bool LiveLayout { get; set; }

    partial void OnLiveLayoutChanged(bool value)
    {
        _rendered = null;
        _nextHerdrCheck = 0;
    }

    // 已应用的城市优先复用音响缓存，草稿的读取不能改动正式方案、计时器或日程。
    private HaloDesk WeatherSourceFor(HaloDeskOptions options)
    {
        _previewDesk.Configure(options);
        return Desk.Options.Place == options.Place ? Desk : _previewDesk;
    }

    [RelayCommand]
    private async Task RefreshWeatherAsync()
    {
        if (SelectedPlace == null) return;
        await WeatherSourceFor(DeskDraft).RefreshAsync(Environment.TickCount64, force: true);
        UpdateDesk(null, Environment.TickCount64);
    }

    private void ReadLayoutData(HaloScreenSimulator screen, HaloProfile profile, DateTime local, long now)
    {
        var board = screen.Board;
        board.LivePreview = true;
        var theme = board.Sources(_scene);
        var home = screen.Home;
        var utc = DateTimeOffset.UtcNow;
        home.Computer = theme?.Computer == true ? _previewDesktop.Sample(now) : null;
        home.UpdateWaiting(board.ReadsHerdr(_scene) ? _herdrSnapshot : null, utc.ToUnixTimeMilliseconds(), _position, false);
        var source = WeatherSourceFor(profile.Desk);
        _previewDesk.Agenda(profile.Agenda);
        var pages = _previewDesk.Snapshot(local, now, utc.ToUnixTimeSeconds(), theme?.Desk == true, HaloDesktopStatus.Battery, theme);
        var weather = theme != null && (theme.Selected(3) || theme.Selected(9) || theme.Selected(10));
        if (weather && profile.Desk.Place != null)
        {
            _ = source.RefreshAsync(now);
            if (source != _previewDesk)
            {
                var reading = source.CurrentWeather(profile.Desk.Place, utc.ToUnixTimeSeconds());
                pages = pages with
                {
                    Weather = reading?.Caption,
                    Rain = profile.Desk.Rain && reading?.Rain is int rain ? $"3h 降水 {rain}%" : null,
                    Range = profile.Desk.TemperatureRange && reading?.RangeUntil > utc.ToUnixTimeSeconds() ? reading.Range : null
                };
            }
        }
        home.Desk = pages with { Timer = Desk.Timer?.Read(now) };
        _liveSource = "实时数据" + (IsTrialClock ? "" : " · 示例歌曲")
            + (weather ? " · " + source.WeatherStatus(utc.ToUnixTimeSeconds()) : "")
            + (theme?.Computer == true && home.Computer == null ? " · 正在采样电脑负载" : "");
    }
    [ObservableProperty] public partial string CityQuery { get; set; } = "";
    [ObservableProperty] public partial string[] CityNames { get; set; } = ["关闭天气"];
    [ObservableProperty] public partial int CityIndex { get; set; }
    [ObservableProperty] public partial string WeatherInfo { get; set; } = "";
    [ObservableProperty] public partial string CityHint { get; set; } = "";
    [ObservableProperty] public partial DateTimeOffset? EventDate { get; set; }
    [ObservableProperty] public partial string EventName { get; set; } = "";
    [ObservableProperty] public partial bool AnnualEvent { get; set; }
    [ObservableProperty] public partial bool ShowUptime { get; set; }
    [ObservableProperty] public partial bool ShowBattery { get; set; }
    private HaloPlace[] _places = [];

    [ObservableProperty] public partial bool ShowHardware { get; set; }
    [ObservableProperty] public partial bool ShowPeripherals { get; set; }
    [ObservableProperty] public partial bool ShowGame { get; set; }
    [ObservableProperty] public partial bool ShowTemperatureRange { get; set; }
    [ObservableProperty] public partial bool ShowRain { get; set; }
    [ObservableProperty] public partial bool AgendaTitles { get; set; }
    [ObservableProperty] public partial string AgendaStatus { get; set; } = "";
    [ObservableProperty] public partial string MeterStatus { get; set; } = "";

    private HaloMeeting[] _agenda = [];
    private Task<HaloMeeting[]>? _importingAgenda;
    private void SetAgenda(HaloMeeting[] items)
    {
        _agenda = items;
        AgendaStatus = $"本次会话 · {items.Length} 项";
        if (_loading) return;
        MarkDraft();
    }

    [RelayCommand]
    private async Task ImportAgendaAsync(string action, CancellationToken token)
    {
        if (action == "Clear") { SetAgenda([]); return; }
        var generation = _generation;
        if (_importingAgenda is { IsCompleted: false }) { AgendaStatus = "正在结束上次导入，请稍后重试。"; return; }
        var titles = AgendaTitles;
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            var (_, path) = await picker.PickSingleFileAsync([".ics"], WindowType.SettingsWindow);
            if (path == null || generation != _generation) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stop = timeout.Token;
            _importingAgenda = Task.Run(async () =>
            {
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                return await HaloMeeting.ReadAsync(input, DateTime.Now, titles, stop).ConfigureAwait(false);
            }, stop);
            var items = await _importingAgenda.WaitAsync(stop);
            if (stop.IsCancellationRequested || generation != _generation) return;
            _importingAgenda = null;
            SetAgenda(items);
            AgendaStatus = $"本次会话 · {items.Length} 项 · " + (titles ? "显示标题" : "已隐藏标题");

        }
        catch (OperationCanceledException) { if (generation == _generation) AgendaStatus = "日程导入超时或取消，原日程不变。"; }
        catch (Exception) { if (generation == _generation) AgendaStatus = "未能读取日历，请检查文件大小、时区和重复规则。原日程不变。"; }
    }

    private HaloMeterPlan _meterPlan = new();
    private void LoadDesk(HaloDeskOptions saved)
    {
        SetCities([], saved.Place);
        EventName = saved.Label;
        EventDate = saved.Anniversary is { } date ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue)) : null;
        AnnualEvent = saved.Annual;
        ShowUptime = saved.Uptime;
        ShowBattery = saved.Battery;
        ShowHardware = saved.Hardware;
        ShowPeripherals = saved.Peripherals;
        ShowGame = saved.Game;
        ShowRain = saved.Rain;
        ShowTemperatureRange = saved.TemperatureRange;
        _meterPlan = saved.MeterPlan ?? new();
        SetAgenda(_draft.Agenda);
    }

    private void SetCities(HaloPlace[] places, HaloPlace? saved)
    {
        // 搜索只替换候选，不能覆盖尚未应用的选项。
        _places = saved == null ? places : [saved, .. places.Where(p => p != saved)];
        CityNames = ["关闭天气", .. _places.Select(p => p.Label)];
        CityIndex = saved == null ? 0 : 1;
    }

    [RelayCommand]
    private async Task FindCityAsync(CancellationToken token)
    {
        var name = CityQuery.Trim();
        if (name.Length < 2) { CityHint = "请输入至少两个字，例如上海。"; return; }
        CityHint = "正在查询…";
        try
        {
            var results = await HaloWeather.SearchAsync(name, token);
            if (token.IsCancellationRequested || CityQuery.Trim() != name) { CityHint = ""; return; }
            if (results.Length == 0) { CityHint = "未找到地点，可试试拼音。"; return; }
            SetCities(results, SelectedPlace);
            CityHint = $"找到 {results.Length} 个地点。请从下拉框选择城市，确认布局中已添加天气，再到控制台应用。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { CityHint = ""; }
        catch (Exception) { CityHint = "暂时无法查询，已保留原有设置。"; }
    }

    private HaloPlace? SelectedPlace => CityIndex > 0 && CityIndex <= _places.Length ? _places[CityIndex - 1] : null;

    private HaloDeskOptions DeskDraft => _draft.Desk with
    {
        Place = SelectedPlace, Anniversary = EventDate is { } date ? DateOnly.FromDateTime(date.Date) : null,
        Label = EventName.Trim(), Annual = AnnualEvent, Uptime = ShowUptime, Battery = ShowBattery,
        Hardware = ShowHardware, Peripherals = ShowPeripherals, Game = ShowGame, Rain = ShowRain,
        TemperatureRange = ShowTemperatureRange,
        MeterPlan = _draft.Desk.MeterPlan == null && _meterPlan == new HaloMeterPlan() ? null : _meterPlan
    };

    [RelayCommand]
    private void RunTimer(string action)
    {
        var now = Environment.TickCount64;
        var timer = Desk.Timer;
        switch (action)
        {
            case "Reset":
                Desk.SetTimer(null);
                TimerStatus = "未计时";
                break;
            case "Toggle" when timer is { } running && !running.Done(now): Desk.SetTimer(running.Toggle(now)); break;
            case "Focus" when timer == null || timer.Value.Done(now):
                Desk.SetTimer(new(now, null, 7200000, true)); break;
            case "Stopwatch" when timer == null || timer.Value.Done(now):
                Desk.SetTimer(new(now, null, 0)); break;
            case "Countdown" when timer == null || timer.Value.Done(now):
                var length = Math.Clamp(TimerMinutes, 0, 5999) * 60 + Math.Clamp(TimerSeconds, 0, 59);
                if (length == 0) { TimerStatus = "请设置至少 1 秒"; return; }
                Desk.SetTimer(new(now, null, length * 1000L)); break;
            default: return;
        }
        PreviewPeriod = (int)HaloPreviewScene.Desk;
        RefreshClockPreview();
    }

    private void UpdateDesk(HaloScreenSimulator? screen, long now)
    {
        var timer = Desk.Timer;
        TimerActive = timer is { } current && !current.Done(now);
        CanStartTimer = !TimerActive;
        TimerAction = timer?.Pause != null ? "继续" : "暂停";
        if (timer != null) TimerStatus = timer.Value.Read(now) ?? "计时结束";
        else if (TimerStatus != "请设置至少 1 秒") TimerStatus = "未计时";
        if (ShowAddInfo || ViewingSources)
        {
            CanRefreshWeather = SelectedPlace != null;
            WeatherInfo = SelectedPlace == null ? "请选择城市" : WeatherSourceFor(DeskDraft).WeatherStatus(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                + (SelectedPlace != Desk.Options.Place ? " · 草稿城市" : "");
            if (ViewingSources) UpdateReadingStatus(now);
            MeterStatus = Slot15 || Slot16 || Slot17
                ? "帧率或温度需由 LibreHardwareMonitor 或 Open Hardware Monitor 提供，未检测到时跳过。" : "";
        }
        if (screen != null) screen.Home.Desk = HaloScreenSimulator.ExampleDesk with { Timer = timer?.Read(now) };
    }
}
