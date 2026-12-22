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
    [ObservableProperty] public partial bool DeskExpanded { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 25;
    [ObservableProperty] public partial int TimerSeconds { get; set; }
    [ObservableProperty] public partial string TimerStatus { get; set; } = "未计时";
    [ObservableProperty] public partial string TimerAction { get; set; } = "暂停";
    [ObservableProperty] public partial bool TimerActive { get; set; }
    [ObservableProperty] public partial bool CanStartTimer { get; set; } = true;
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
    [ObservableProperty] public partial string DeskInfo { get; set; } = "";
    private HaloPlace[] _places = [];

    [ObservableProperty] public partial bool ShowHardware { get; set; }
    [ObservableProperty] public partial bool ShowPeripherals { get; set; }
    [ObservableProperty] public partial bool ShowGame { get; set; }
    [ObservableProperty] public partial bool ShowTemperatureRange { get; set; }
    [ObservableProperty] public partial bool ShowRain { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CustomDesk))]
    public partial int DeskTemplate { get; set; }
    public bool CustomDesk => DeskTemplate == 3;
    public string[] DeskFields => HaloDeskPair.Labels;
    [ObservableProperty] public partial int DeskLeft { get; set; }
    [ObservableProperty] public partial int DeskRight { get; set; } = 1;
    [ObservableProperty] public partial bool AgendaTitles { get; set; }
    [ObservableProperty] public partial string AgendaStatus { get; set; } = "";
    [ObservableProperty] public partial string MeterStatus { get; set; } = "";

    private Task<HaloMeeting[]>? _importingAgenda;
    [RelayCommand]
    private async Task ImportAgendaAsync(string action, CancellationToken token)
    {
        if (action == "Clear") { Desk.Agenda([]); AgendaStatus = "已清除日程。"; return; }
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
            Desk.Agenda(items);
            AgendaStatus = $"本次会话 · {items.Length} 项 · " + (titles ? "显示标题" : "已隐藏标题");
            PreviewPeriod = (int)HaloPreviewScene.Desk;
            _simulator?.Home.Auto();
            RefreshClockPreview();
        }
        catch (OperationCanceledException) { if (generation == _generation) AgendaStatus = "日程导入超时或取消，原日程不变。"; }
        catch (Exception) { if (generation == _generation) AgendaStatus = "未能读取日历，请检查文件大小、时区和重复规则。原日程不变。"; }
    }

    private HaloMeterPlan _meterPlan = new();
    [ObservableProperty] public partial int MeterIndex { get; set; }
    public string[] MeterItems => _meterPlan.Order.Select(c =>
        HaloMeterPlan.Labels[c - '0'] + (_meterPlan.Includes((HaloMeter)(c - '0')) ? "" : " · 已隐藏")).ToArray();

    [RelayCommand]
    private void ArrangeMeter(string action)
    {
        _meterPlan = _meterPlan.Change(MeterIndex, action, out int selected);
        OnPropertyChanged(nameof(MeterItems));
        MeterIndex = selected;
        DeskInfo = "点「保存桌面信息」应用新的监测顺序和显隐。";
    }

    private void LoadDesk()
    {
        var saved = Desk.Options;
        SetCities([]);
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
        DeskLeft = (int)(saved.Pair?.Left ?? HaloDeskField.Cpu);
        DeskRight = (int)(saved.Pair?.Right ?? HaloDeskField.Memory);
        DeskTemplate = saved.Template;
        _meterPlan = saved.MeterPlan ?? new();
        AgendaStatus = $"本次会话 · {Desk.Meetings} 项";
    }

    private void SetCities(HaloPlace[] places)
    {
        // 城市搜索只更新候选。保存其他桌面选项时不能顺带启用天气或改成搜索结果的第一座城市。
        var saved = Desk.Options.Place;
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
            SetCities(results);
            CityHint = "请在列表中选定城市，再点「保存桌面信息」。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { CityHint = ""; }
        catch (Exception) { CityHint = "暂时无法查询，已保留原有设置。"; }
    }

    [RelayCommand]
    private void SaveDesk()
    {
        if (CityIndex < 0 || CityIndex > _places.Length || FindCityCommand.IsRunning)
        {
            DeskInfo = "请先选定城市或关闭天气。";
            return;
        }
        var pair = new HaloDeskPair((HaloDeskField)DeskLeft, (HaloDeskField)DeskRight);
        if (CustomDesk && !pair.Valid()) { DeskInfo = "请选择两个不同的信息项。"; return; }
        var options = new HaloDeskOptions(CityIndex == 0 ? null : _places[CityIndex - 1],
            EventDate is { } date ? DateOnly.FromDateTime(date.Date) : null,
            EventName.Trim(), AnnualEvent, ShowUptime, ShowBattery, ShowHardware, ShowPeripherals, ShowGame, ShowRain, Math.Max(0, DeskTemplate), ShowTemperatureRange, _meterPlan, pair.Valid() ? pair : null);
        if (!options.Valid()) { DeskInfo = "纪念日名称最多 3 个汉字或 6 个半角字符。"; return; }
        if (!_haloPixelBarService.SaveDesk(options)) { DeskInfo = "未能写入本机设置。"; return; }
        CityHint = "";
        DeskInfo = "已保存到本机。在「自定义时钟页」为白天或夜间勾选「桌面信息」后可轮播。";
        PreviewPeriod = (int)HaloPreviewScene.Desk;
        _simulator?.Home.Auto();
        RefreshClockPreview();
    }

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

    private void UpdateDesk(HaloScreenSimulator screen, long now)
    {
        var timer = Desk.Timer;
        TimerActive = timer is { } current && !current.Done(now);
        CanStartTimer = !TimerActive;
        TimerAction = timer?.Pause != null ? "继续" : "暂停";
        if (timer != null) TimerStatus = timer.Value.Read(now) ?? "计时结束";
        else if (TimerStatus != "请设置至少 1 秒") TimerStatus = "未计时";
        var utc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var deskScene = PreviewPeriod == (int)HaloPreviewScene.Desk;
        var include = deskScene || (PreviewPeriod == (int)HaloPreviewScene.Day ? DayDesk :
            PreviewPeriod == (int)HaloPreviewScene.Night ? NightDesk : IsLyricDemo && Draft.At(DateTime.Now.TimeOfDay).Desk);
        if (include || DeskExpanded) _ = Desk.RefreshAsync(now);
        WeatherInfo = Desk.WeatherStatus(utc);
        screen.Home.Desk = Desk.Snapshot(DateTime.Now, now, utc, include, HaloDesktopStatus.Battery);
        MeterStatus = screen.Home.Desk.Meters is { Length: > 0 } pages ? string.Join(" · ", pages.Select(p => p.Page)) : "在桌面信息页显示可用读数；无来源自动跳过。";
    }
}
