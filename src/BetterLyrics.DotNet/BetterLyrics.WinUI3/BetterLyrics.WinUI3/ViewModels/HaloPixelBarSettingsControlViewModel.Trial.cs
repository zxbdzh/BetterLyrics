using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;

namespace BetterLyrics.WinUI3.ViewModels;

public sealed record HaloTrialClip(int Index, string Time, string Label, string Hint);

public partial class HaloPixelBarSettingsControlViewModel
{
    private static readonly string[] TrialScenes = ["听歌", "无歌词时段", "暂停", "白天", "夜间"];
    private static readonly string[][] Clips = [HaloRehearsal.Example.Labels, HaloRehearsal.Breaks.Labels,
        ["歌词", "间奏", "纯音乐", "直接看回钟"], ["上一页", "下一页"], ["上一页", "下一页"]];
    private static readonly string[] LightClips = ["轻声", "连续四拍", "短暂静音", "换歌"];
    private HaloScreenSimulator? _trial;
    private HaloRehearsal _material = HaloRehearsal.Example;
    private HaloProfile? _rendered;
    private (HaloProfile Profile, AppColor Color)? _frozenLamp;
    private object? _song, _lyrics;
    private long _lastTick, _pausedSince;
    private int? _pausedFor;
    private DateTime _trialTime;
    private int _from, _to, _position, _pauseAt;
    private bool _movingSlider, _auto, _testingLight;
    private string _source = "";

    [ObservableProperty] public partial HaloScreenFrame TrialFrame { get; set; } = new("", Protocol.Layout.Center);
    [ObservableProperty] public partial AppColor TrialColor { get; set; }
    [ObservableProperty] public partial string TrialSource { get; set; } = "";
    [ObservableProperty] public partial string TrialLight { get; set; } = "";
    [ObservableProperty] public partial string TrialTime { get; set; } = "";
    [ObservableProperty] public partial string TrialEnd { get; set; } = "";
    [ObservableProperty] public partial double TrialLength { get; set; } = 34;
    [ObservableProperty] public partial double TrialSeconds { get; set; }
    [ObservableProperty] public partial bool Following { get; set; }
    [ObservableProperty] public partial bool Frozen { get; set; }
    [ObservableProperty] public partial bool Comparing { get; set; }
    [ObservableProperty] public partial int TrialScene { get; set; }
    [ObservableProperty] public partial int TrialClip { get; set; }
    [ObservableProperty] public partial int TrialPane { get; set; }
    [ObservableProperty] public partial bool AddInfo { get; set; }
    [ObservableProperty] public partial bool SyncOpen { get; set; }
    public bool ShowAddInfo => NormalView && AddInfo && IsTrialClock && ShowScreenOptions && OldClock;
    partial void OnAddInfoChanged(bool value) => OnPropertyChanged(nameof(ShowAddInfo));
    [ObservableProperty] public partial HaloTrialClip[] TrialClips { get; set; } = [];
    private string[] ClipNames => _testingLight ? LightClips : Clips[TrialScene];
    private string[] ClipHints => _testingLight ? ["轻声起伏", "疏密对比", "保留底色", "过渡到下一首"] : TrialScene switch
    {
        0 => ["灯塔亮起来", "当潮声漫过这座小城…", "你还记得吗", "3、2、1"],
        1 => ["曲名与歌手", "当前进度和总时长", "不再倒数", "长曲名与进度"],
        2 => ["停在当前句", "停在当前进度", "保留曲名", "按时段显示时钟"],
        _ => ["", ""]
    };
    private string[] ClipTimes => _testingLight ? ["00:00", "00:02", "00:04", "00:06"] : TrialScene switch
    {
        0 or 1 => (TrialScene == 0 ? HaloRehearsal.Example : HaloRehearsal.Breaks).Starts.Select(ms => HaloClockHome.Stamp(ms)).ToArray(), _ => ["", "", "", ""]
    };
    public string TrialHeading => _auto ? "示例演示" : Following && _song != null ? "跟随播放" : "独立试调";
    public string PaneHeading => TrialPane == 1 ? "灯光 · 全局" :
        (IsTrialBreak ? LayoutScenes[(int)TargetScene] : TrialScenes[TrialScene]) + "设置";
    public string FreezeLabel => Frozen ? "继续" : "定格";
    public string AutoLabel => _auto ? "跳到下一段" : "自动演示";
    public bool IsTrialClock => TrialScene >= 3 && !_testingLight;
    public bool IsTrialLyrics => TrialScene == 0;
    public bool IsTrialPause => TrialScene == 2;
    public bool IsTrialBreak => TrialScene == 1;
    public bool IsTrialDay => TrialScene == 3;
    public bool IsTrialNight => TrialScene == 4;
    public string ClockListKey => IsTrialNight ? "夜间信息清单" : "白天信息清单";
    public bool ShowScreenOptions => TrialPane == 0;
    public bool ShowLightOptions => TrialPane == 1;
    public bool ShowScreenFollow => !IsTrialClock;
    public bool HasClips => !IsTrialClock;
    public string AccentLabel => Rhythm.UseAccent ? "固定主色" : "备用色";
    public string HoldLabel => Comparing ? (_pending == null ? "正在看原方案" : "正在看待应用") : CompareLabel;
    // 确认期间只隐藏普通核对区，取消后保留之前的展开状态和两个快照。
    public bool HasChanges => ConfirmText.Length == 0 && (ChangesLabel.Length != 0 || DraftHint.Length > 0);
    public bool ShowChanges => ChangesOpen && HasChanges;
    public bool ShowPending => ConfirmText.Length == 0 && PendingText.Length != 0;
    public string ChangeSummary => ChangesOpen ? "收起明细" : ChangesLabel.Length > 0 ? $"{ChangesLabel} · 明细" : "查看草稿";
    public string ReviewTitle => ChangesLabel.Length == 0 ? "检查草稿" : ChangesLabel + (_pending == null ? " · 相对原方案" : " · 相对待应用方案");
    public bool ShowMain => NormalView && !HasProfileError && MainActionText.Length > 0 && ConfirmText.Length == 0;
    public bool ShowOriginal => CanConfirmOriginal && !HasProfileError && ConfirmText.Length == 0;
    public string ActionCancelLabel => _profileConfirmation == ConfirmKind.Queue ? "暂不安排" : "取消";
    public bool ShowStop => CanStopTakeover && ConfirmText.Length == 0;
    public string ActionConfirmLabel => _profileConfirmation switch
    {
        ConfirmKind.Stop => "确认停止", ConfirmKind.Discard => "放弃修改", ConfirmKind.Queue => "确认安排",
        ConfirmKind.Original => "是原音响", _ => "确认切换"
    };

    partial void OnChangesLabelChanged(string value) => NotifyChangeSummary();
    partial void OnChangesOpenChanged(bool value) => NotifyChangeSummary();
    partial void OnDraftHintChanged(string value)
    {
        OnPropertyChanged(nameof(ShowDraftHint));
        NotifyChangeSummary();
    }
    private void NotifyChangeSummary()
    {
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ShowChanges));
        OnPropertyChanged(nameof(ChangeSummary));
    }
    partial void OnMainActionTextChanged(string value) => OnPropertyChanged(nameof(ShowMain));
    partial void OnCanStopTakeoverChanged(bool value) => OnPropertyChanged(nameof(ShowStop));
    partial void OnConfirmTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowMain));
        OnPropertyChanged(nameof(ShowStop));
        OnPropertyChanged(nameof(ActionConfirmLabel));
        OnPropertyChanged(nameof(ActionCancelLabel));
        OnPropertyChanged(nameof(ShowOriginal));
        OnPropertyChanged(nameof(ShowPending));
        NotifyChangeSummary();
    }
    partial void OnTrialPaneChanged(int value)
    {
        OnPropertyChanged(nameof(PaneHeading));
        OnPropertyChanged(nameof(ShowScreenOptions));
        OnPropertyChanged(nameof(ShowLightOptions));
        OnPropertyChanged(nameof(ShowAddInfo));
    }
    partial void OnComparingChanged(bool value)
    {
        OnPropertyChanged(nameof(HoldLabel));
        if (_statusTimer != null) RenderTrial(Environment.TickCount64);
    }
    partial void OnCompareLabelChanged(string value) => OnPropertyChanged(nameof(HoldLabel));
    partial void OnFrozenChanged(bool value)
    {
        if (!value) _previewMember = null;
        OnPropertyChanged(nameof(FreezeLabel));
    }
    partial void OnLabOpenChanged(bool value)
    {
        if (_statusTimer == null) return;
        if (value) RefreshClockPreview();
        else
        {
            _lightPreparation?.Cancel();
            _lastTick = Environment.TickCount64;
            RenderTrial(_lastTick);
        }
    }

    private void StartTrial() => Follow();
    private void StopTrial()
    {
        // 先停掉触发绘制的属性回调，再释放歌词快照和模拟屏。
        WorkspaceIndex = 0;
        LabOpen = false;
        Comparing = false;
        _trial?.Dispose();
        _trial = null;
        _frozenLamp = null;
        _material = HaloRehearsal.Example;
        _song = _lyrics = null;
        _rendered = null;
        TrialFrame = new("", Protocol.Layout.Center);
        TrialSource = TrialLight = _source = "";
        TrialColor = default;
    }

    private void UpdateTrialControls()
    {
        var times = ClipTimes;
        var hints = ClipHints;
        var clips = ClipNames.Select((name, i) => new HaloTrialClip(i, times[i], name, hints[i])).ToArray();
        if (!TrialClips.SequenceEqual(clips))
        {
            TrialClips = clips;
            // 列表换源会重置选择；宽窄两种列表都要在新片段可用后重新定位。
            OnPropertyChanged(nameof(TrialClip));
        }
        RefreshPages();
        foreach (var property in new[] { nameof(TrialHeading), nameof(PaneHeading), nameof(EditLayoutLabel), nameof(ShowAddInfo), nameof(IsTrialClock), nameof(IsTrialLyrics), nameof(IsTrialPause), nameof(IsTrialBreak),
            nameof(IsTrialDay), nameof(IsTrialNight), nameof(ClockListKey), nameof(OldClock), nameof(CustomClock), nameof(ShowClips), nameof(HasClips), nameof(AutoLabel), nameof(ShowScreenFollow) }) OnPropertyChanged(property);
    }

    [RelayCommand]
    private void Follow()
    {
        WorkspaceIndex = 0;
        _auto = _testingLight = Frozen = AddInfo = false;
        TrialScene = 0;
        TrialClip = -1;
        Following = true;
        _song = _lyrics = null;
        _rendered = null;
        _pausedSince = 0;
        _lastTick = Environment.TickCount64;
        ReadPlayback(_lastTick);
        UpdateTrialControls();
        RenderTrial(_lastTick);
    }

    private void ReadPlayback(long now)
    {
        var service = _haloPixelBarService;
        var song = service.SongIdentity;
        var lyrics = service.LyricsIdentity;
        if (song == null)
        {
            // 没有正在播放的歌时仍可立即试看；用户主动选择片段后不再跟随切歌。
            if (_song != null || _rendered == null || _material != HaloRehearsal.Example)
                SelectSample(0, 0);
            if (_song != null)
            {
                _song = _lyrics = null;
                OnPropertyChanged(nameof(TrialHeading));
            }
            _pausedSince = 0;
            _source = "深海来信 · 示例曲";
            return;
        }
        if (!ReferenceEquals(_song, song) || !ReferenceEquals(_lyrics, lyrics))
        {
            if (service.ReadRehearsal() is not { } copy)
            {
                if (_to <= _from) SelectSample(0, 0);
                return;
            }
            _song = song;
            OnPropertyChanged(nameof(TrialHeading));
            _lyrics = lyrics;
            _pausedSince = 0;
            UseMaterial(copy, 0, copy.Duration);
            _source = copy.Song.Title + (copy.Starts.Length == 0 ? " · 暂无歌词" : " · 当前歌曲");
        }
        _position = (int)Math.Clamp(service.PlaybackPositionMs, 0, _to - 1);
        _pausedSince = service.Playing ? 0 : _pausedSince == 0 ? now : _pausedSince;
    }

    private void UseMaterial(HaloRehearsal material, int from, int to)
    {
        _pausedFor = null;
        _trialTime = default;
        _frozenLamp = null;
        _material = material;
        _from = _position = from;
        _to = Math.Max(from + 1, to);
        _rendered = null;
        _lastTick = Environment.TickCount64;
    }

    [RelayCommand]
    private void PickScene(string index)
    {
        if (!int.TryParse(index, out int scene) || (uint)scene >= TrialScenes.Length) return;
        WorkspaceIndex = 0;
        TrialScene = scene;
        TrialPane = 0;
        _testingLight = false;
        AddInfo = false;
        SelectedPage = -1;
        PickClip("0");
    }

    [RelayCommand]
    private void PickClip(string index)
    {
        if (!int.TryParse(index, out int clip) || (uint)clip >= ClipNames.Length) return;
        _auto = Following = false;
        _pausedSince = 0;
        TrialClip = clip;
        var scene = TrialScene;
        // 只在用户选段时捕获歌曲，之后切歌、歌词刷新、按住对比都不换素材。
        var snapshot = scene < 3 && !_testingLight ? _haloPixelBarService.ReadRehearsal() : null;
        var kind = scene == 2 ? (clip == 0 ? 0 : 1) : scene;
        var segment = scene == 2 && clip == 2 ? 3 : clip;
        if (_testingLight)
        {
            UseMaterial(HaloRehearsal.Example, clip * 2000, 8000);
            _source = "试灯";
        }
        else
        {
            (int Start, int End)? range = null;
            if (snapshot != null && !(scene == 2 && clip == 3))
            {
                using var search = new HaloScreenSimulator(Settings, Draft, [], HaloPreviewScene.Lyrics, 0, snapshot);
                range = search.FindClip(kind, segment);
            }
            if (range is { } part && snapshot != null)
            {
                UseMaterial(snapshot, part.Start, part.End);
                _source = "当前歌曲片段 · " + snapshot.Song.Title;
            }
            else
            {
                SelectSample(kind, segment);
                if (snapshot != null && !(clip == 3 && scene == 2))
                    _source = "示例" + ClipNames[clip] + (scene == 0 && clip == 2 ? " · 当前歌曲无分唱标记" : " · 当前歌曲缺少此片段");
            }
            if (scene == 2)
            {
                _pauseAt = clip == 2 ? Math.Min(_to - 1, _from + 9000) : _from;
                _position = _from = 0;
                _to = (PauseReturnSeconds + 4) * 1000;
                if (clip == 3) _position = _from = PauseReturnSeconds * 1000;
            }
        }
        UpdateTrialControls();
        RenderTrial(_lastTick);
    }

    private void SelectSample(int scene, int clip)
    {
        _source = "深海来信 · 示例曲";
        if (scene >= 3)
        {
            _source = "示例时间与读数";
            UseMaterial(HaloRehearsal.Example, 0, 3600000);
        }
        else if (scene == 1 && clip == 3)
        {
            UseMaterial(HaloRehearsal.LongTitle, 0, 18000);
            _source = "长曲名 · 纯音乐示例";
        }
        else
        {
            var data = scene == 0 ? HaloRehearsal.Example : HaloRehearsal.Breaks;
            int end = scene == 0 ? (clip == 3 ? data.Duration : data.Starts[clip + 1]) : new[] { 9000, 30000, 48000 }[clip];
            UseMaterial(data, data.Starts[clip], Following ? data.Duration : end);
        }
    }

    [RelayCommand]
    private void TryLight()
    {
        _testingLight = true;
        Frozen = false;
        PickClip("0");
    }

    [RelayCommand]
    private void Showcase()
    {
        if (_auto)
        {
            _position = _position switch { < 4000 => 4000, < 9000 => 9000, < 13000 => 13000, < 17000 => 17000, _ => 0 };
        }
        else
        {
            _testingLight = Following = false;
            _auto = true;
            TrialScene = 0;
            TrialClip = -1;
            UseMaterial(HaloRehearsal.Example, 0, 21000);
            _source = "深海来信 · 示例演示";
        }
        Frozen = false;
        UpdateTrialControls();
    }

    private void Detach()
    {
        if (!Following) return;
        _pausedSince = 0;
        Following = false;
        if (_song != null) _source = "当前歌曲片段 · " + _material.Song.Title;
        UpdateTrialControls();
    }

    [RelayCommand]
    private void Freeze()
    {
        // 先保存与当前帧对应的灯色。脱离播放后不能再去读另一首歌的颜色。
        _frozenLamp = Following && !Frozen && TrialLight == "当前歌曲" && _rendered != null
            ? (_rendered, TrialColor) : null;
        Detach();
        Frozen = !Frozen;
        _lastTick = Environment.TickCount64;
    }

    [RelayCommand]
    private void Replay()
    {
        Detach();
        Frozen = false;
        _position = _from;
        _rendered = null;
    }

    partial void OnTrialSecondsChanged(double value)
    {
        if (_movingSlider || !double.IsFinite(value)) return;
        _previewMember = null;
        Detach();
        var pos = Math.Clamp((int)(value * 1000), 0, (int)(TrialLength * 1000) - 1);
        if (pos < _from || pos >= _to)
        {
            _from = 0;
            _to = (int)(TrialLength * 1000);
            TrialClip = -1;
        }
        _position = pos;
        _frozenLamp = null;
        _pausedFor = null;
        _lastTick = Environment.TickCount64;
        RenderTrial(_lastTick);
    }

    [RelayCommand]
    private void TrialPage(string direction)
    {
        // 连续勾选后立刻翻页时，先用最新草稿建立轮播。
        if (_draftDirty) RenderTrial(Environment.TickCount64);
        // 试排只翻选中的轮播组，不改变方案中的托盘常用组。
        bool selected = EditingFrame && _trial!.Board.Select(Editor.Column);
        _previewMember = null;
        _trial?.NextPage(_position, direction == "Previous");
        RenderTrial(Environment.TickCount64);
        if (selected && _trial?.Board.VisibleItem(Editor.Column) is int index)
        {
            if (Frozen) _previewMember = (Editor.Column, index);
            if (index == Editor.Index) return;
            Editor = Editor with { Index = index };
            LayoutChanged?.Invoke();
        }
    }

    [RelayCommand]
    private void TryDefaults()
    {
        LoadClockDraft(HaloClockSettings.Information, ClockPhrases);
        RefreshPages();
        MarkDraft();
    }

    private void RenderTrial(long now)
    {
        if (ViewingSources) { _lastTick = now; return; }
        if (LabOpen || _to <= _from && !Following) return;
        if (Following) ReadPlayback(now);
        if (!Frozen && (!Following || _song == null))
        {
            _position += (int)Math.Clamp(now - _lastTick, 0, int.MaxValue - _position);
            if (_position >= _to)
            {
                if (_auto) { _auto = false; Frozen = true; _position = _to - 1; UpdateTrialControls(); }
                else _position = _from + (_position - _from) % (_to - _from);
            }
        }
        _lastTick = now;
        if (_draftDirty) CaptureDraft();
        var profile = Comparing ? _baseline : _draft;
        var scene = IsTrialClock ? (HaloPreviewScene)(TrialScene - 3) : HaloPreviewScene.Lyrics;
        if (_trial == null || _rendered != profile)
        {
            _trial?.Dispose();
            _rendered = profile;
            var settings = profile.ToSettings();
            var clock = profile.ClockHome;
            // 试排可以在内置钟或关闭屏幕跟随时使用，不改变真实接管开关。
            if (EditingLayout)
            {
                settings.ScreenFollowPlayback = true;
                clock = clock with { Enabled = true };
            }
            _trial = new HaloScreenSimulator(settings, clock, HaloClockHome.Lines(profile.Phrases), scene, 0, _material);
            // 旧布局只投影到模拟屏，保证文字与可点区域按同一份列宽排版。仅打开编辑器不迁移设置。
            var preview = EditingLayout && !Comparing && OriginalLayout && HaloLayout.Error(Editor.Row, _scene) == null
                ? profile with { Layouts = profile.Layouts.Set(_scene, Editor.Row) } : profile;
            _trial.Board.Configure(preview, sample: true);
            _trial.Home.Desk = HaloScreenSimulator.ExampleDesk;
        }
        _trial.Board.PreviewItem = EditingLayout && !Comparing && Frozen ? _previewMember : null;
        int pos = _position;
        // 定格保留已等的暂停秒数与屏幕时间；按住对比时只更换方案。
        if (Following || !Frozen)
            _pausedFor = Following && _pausedSince != 0 ? (int)Math.Clamp(now - _pausedSince, 0, 61000) : null;
        int? paused = _pausedFor;
        if (IsTrialPause && !_testingLight) { paused = pos; pos = _pauseAt; }
        if (_auto)
        {
            // 用同一段样例跳过等待；最后一次续播也必须走真正的歌词定位。
            if (pos is >= 13000 and < 17000) paused = pos < 15000 ? 0 : 61000;
            pos = pos switch { < 4000 => pos, < 9000 => pos + 4000, < 13000 => pos + 14000, < 17000 => 27000, _ => pos + 1000 };
        }
        if (Following && _song != null) _trialTime = DateTime.Now;
        else if (!Frozen || _trialTime == default) _trialTime = new DateTime(2025, 6, 18, IsTrialNight ? 23 : 14, IsTrialNight ? 8 : 36, 0);
        var time = LiveLayout && EditingLayout ? DateTime.Now : _trialTime;
        if (LiveLayout && EditingLayout) ReadLayoutData(_trial, profile, time, now);
        // 关闭屏幕跟随时只换画面：内置钟占位照旧，灯光仍按真实播放处理。
        if (!EditingLayout && !profile.ClockHome.Enabled && (IsTrialClock || !profile.ScreenFollowPlayback || paused >= profile.PauseReturnSeconds * 1000))
            TrialFrame = new("音响内置钟", Protocol.Layout.Center);
        else TrialFrame = IsTrialClock ? _trial.Render(time, _position) : _trial.RenderAt(time, _position, pos, paused);
        EditingFrame = EditingLayout && !Comparing && _trial.Board.Active == _scene && HaloLayout.Same(Editor.Row, _trial.Board.Row);
        TrialSource = LiveLayout && EditingLayout ? _liveSource : _testingLight ? "试灯 · " + (profile.Rhythm.WindowColor != HaloWindowColor.None &&
            _haloPixelBarService.ReadWindowColor(profile.Rhythm.WindowColor) == null ? "备用色" :
            profile.Rhythm.WindowColor == HaloWindowColor.None && profile.FollowCover ? "示例封面" : profile.ColorLabel) : _source;
        DrawTrialLamp(profile, paused);
        if (IsTrialClock) return;
        _movingSlider = true;
        var duration = _testingLight || IsTrialPause || _auto ? _to : _material.Duration;
        TrialLength = duration / 1000d;
        TrialSeconds = _position / 1000d;
        TrialTime = HaloClockHome.Stamp(_position);
        TrialEnd = HaloClockHome.Stamp(duration);
        _movingSlider = false;
    }

    private void DrawTrialLamp(HaloProfile profile, int? paused)
    {
        if (!profile.MusicLight && (!_testingLight || Comparing))
        {
            TrialLight = "律动未开启";
            TrialColor = new(255, 50, 63, 75);
            return;
        }
        if (IsTrialClock || paused >= profile.PauseReturnSeconds * 1000)
        {
            TrialLight = "原灯效";
            TrialColor = new(255, 50, 63, 75);
            return;
        }
        var live = Following ? _haloPixelBarService.ConfirmedProfile : _frozenLamp?.Profile;
        if (live != null && live.MusicLight == profile.MusicLight && live.Rhythm == profile.Rhythm &&
            live.Brightness == profile.Brightness && live.FollowCover == profile.FollowCover &&
            (Following ? _haloPixelBarService.ReadPlayingColor(_song) : Frozen ? _frozenLamp?.Color : null) is { } color)
        {
            TrialColor = color;
            TrialLight = "当前歌曲";
            return;
        }
        if (_testingLight) TrialClip = _position / 2000;
        TrialLight = !profile.MusicLight ? "仅预览 · 未开启" : "示例节奏";
        TrialColor = HaloLightDemo.Trial(PreviewRhythm(profile.Rhythm), profile.Brightness, _position, paused != null);
    }
}
