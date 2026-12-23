using BetterLyrics.Core.Models.Domain;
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
    [ObservableProperty] public partial int Mood { get; set; }
    [ObservableProperty] public partial int GapArt { get; set; }
    [ObservableProperty] public partial int FadeTime { get; set; } = 1;
    [ObservableProperty] public partial bool LinkCover { get; set; }
    [ObservableProperty] public partial AppColor MarkerTint { get; set; } = new(255, 255, 147, 94);
    [ObservableProperty] public partial string ScoreStatus { get; set; } = "";
    [ObservableProperty] public partial string CoverStatus { get; set; } = "";
    [ObservableProperty] public partial int MarkerIndex { get; set; } = -1;
    [ObservableProperty] public partial string[] Markers { get; set; } = [];
    private HaloCue[] _cues = [];
    private object? _coverImage;
    private AppColor? _coverTint, _sceneTint;
    private CancellationTokenSource? _coverWork;
    private long _checkCoverAt;
    private object? _coverSong;
    private string? _draftSong;
    private bool _boundScore;
    private void BindScore()
    {
        if (_boundScore) return;
        _draftSong = _haloPixelBarService.SongKey;
        _boundScore = true;
    }

    partial void OnGapArtChanged(int value)
    {
        if (!IsLyricDemo) return;
        BindScore();
        if (value == 3) PrepareGapSpectrum();
    }
    partial void OnFadeTimeChanged(int value) { if (IsLyricDemo) BindScore(); }
    private (HaloSpectrum? Source, int Style, int Bars, int Gain, HaloPixels[] Frames) _gapSpectrum;
    private void PrepareGapSpectrum()
    {
        if (_spectrum == null) _ = PrepareSpectrumAsync(_generation);
    }
    private HaloPixels[]? _walking;
    private (HaloPixelArt? Source, int Threshold, bool Invert, HaloPixels[] Frames) _gap;

    partial void OnLinkCoverChanged(bool value) => ForgetCover();

    private void ForgetCover()
    {
        _coverWork?.Cancel();
        _coverWork = null;
        _coverImage = null;
        _coverTint = null;
        _coverSong = null;
        CoverStatus = "";
        _checkCoverAt = 0;
    }

    private void ResetScore()
    {
        LinkCover = false;
        ForgetCover();
        SetMarkers([]);
        ScoreStatus = "";
        _gap = default;
        _gapSpectrum = default;
        GapArt = 0;
        _draftSong = null;
        _boundScore = false;
        _sceneTint = null;
    }

    private async Task RefreshCoverAsync()
    {
        var identity = _haloPixelBarService.SongIdentity;
        var art = _haloPixelBarService.Cover;
        if (ReferenceEquals(_coverSong, identity) && ReferenceEquals(_coverImage, art) && CoverStatus != "") return;
        ForgetCover();
        _coverSong = identity;
        _coverImage = art;
        CoverStatus = "无可用封面 · 使用示例色";
        if (art == null || identity == null) return;
        using var request = new CancellationTokenSource();
        _coverWork = request;
        try
        {
            var color = await _haloPixelBarService.ReadCoverAsync(request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(identity, _haloPixelBarService.SongIdentity) || !ReferenceEquals(art, _haloPixelBarService.Cover)) return;
            if (color is not { } tint) return;
            _coverTint = tint;
            CoverStatus = $"模拟屏 · 当前封面 #{tint.R:X2}{tint.G:X2}{tint.B:X2}";
        }
        catch (Exception) { if (!request.IsCancellationRequested) CoverStatus = "取色失败 · 使用示例色"; }
        finally { if (_coverWork == request) _coverWork = null; }
    }

    private HaloScreenFrame ScoreScreen(HaloScreenFrame screen, HaloScreenSimulator simulator)
    {
        if (LinkCover && (!ReferenceEquals(_coverSong, _haloPixelBarService.SongIdentity) || !ReferenceEquals(_coverImage, _haloPixelBarService.Cover)))
            ForgetCover();
        if (LinkCover && Environment.TickCount64 >= _checkCoverAt)
        {
            _ = RefreshCoverAsync();
            _checkCoverAt = Environment.TickCount64 + 500;
        }
        _sceneTint = null;
        if (simulator.IsPaused) return screen;
        var ms = simulator.PositionMs;
        if (LinkCover || _cues.Length > 0 && ms >= _cues[0].Ms)
        {
            _sceneTint = HaloScore.At(_cues, ms, FadeTime, _coverTint ?? DemoAccent);
            screen = screen with { Tint = _sceneTint };
        }
        if (!simulator.FreeForArt || GapArt <= 0) return screen;
        HaloPixels[] art;
        int delay = 100;
        if (GapArt == 1) art = _walking ??= HaloPixelArt.Cat(false);
        else if (GapArt == 3)
        {
            if (_spectrum == null) return screen;
            var style = Math.Clamp(SpectrumStyle, 0, 2);
            var bars = 16 << Math.Clamp(BarCountIndex, 0, 2);
            if ((_gapSpectrum.Source, _gapSpectrum.Style, _gapSpectrum.Bars, _gapSpectrum.Gain) != (_spectrum, style, bars, SpectrumGain))
                _gapSpectrum = (_spectrum, style, bars, SpectrumGain, _spectrum.Draw(style, bars, SpectrumGain));
            art = _gapSpectrum.Frames;
        }
        else
        {
            if (_art == null) return screen;
            if (_gap.Source != _art || _gap.Threshold != Threshold || _gap.Invert != InvertArt)
                _gap = (_art, Threshold, InvertArt, _art.Convert(Threshold, InvertArt));
            art = _gap.Frames;
            delay = Math.Clamp(_animationDelay, 50, 1000);
        }
        return screen with { Pixels = art[ms / delay % art.Length] };
    }

    private AppColor ScoreLight(AppColor color)
    {
        if (_sceneTint is not { } tint) return color;
        var level = Math.Max(color.R, Math.Max(color.G, color.B));
        return HaloScore.Blend(default, tint, level / 255d);
    }

    private void SetMarkers(HaloCue[] cues)
    {
        _cues = cues;
        Markers = cues.Select(c => $"{c.Ms / 60000:00}:{c.Ms / 1000 % 60:00}.{c.Ms / 100 % 10} · #{c.Color.R:X2}{c.Color.G:X2}{c.Color.B:X2}").ToArray();
        MarkerIndex = -1;
    }

    [RelayCommand]
    private void EditScore(string action)
    {
        if (!IsLyricDemo || _simulator == null) return;
        switch (action)
        {
            case "Preset":
                BindScore();
                ApplyRhythm(KeepBeat(HaloScore.Preset(Mood)));
                ScoreStatus = "已更新通用律动偏好，不影响已开始的跟随。";
                return;
            case "Add":
                var time = _simulator.PositionMs / 100 * 100;
                if (!HaloScore.Usable(MarkerTint)) { ScoreStatus = "请选择更明亮的颜色。"; return; }
                var others = _cues.Where(c => c.Ms != time).ToArray();
                if (others.Length >= 16) { ScoreStatus = "最多 16 个色标，请先移除一个。"; return; }
                BindScore();
                SetMarkers(others.Append(new(time, MarkerTint)).OrderBy(c => c.Ms).ToArray());
                MarkerIndex = Array.FindIndex(_cues, c => c.Ms == time);
                break;
            case "Remove" when (uint)MarkerIndex < _cues.Length:
                SetMarkers(_cues.Where((_, i) => i != MarkerIndex).ToArray());
                break;
            case "Seek" when (uint)MarkerIndex < _cues.Length:
                _simulator.Seek(_cues[MarkerIndex].Ms, Environment.TickCount64);
                break;
            case "Reset": ResetScore(); break;
            default: ScoreStatus = "请先选择色标。"; return;
        }
        ScoreStatus = $"{_cues.Length}/16 个色标 · 时间以歌词演示为准";
    }

    [RelayCommand]
    private void SongScore(string action)
    {
        if (!IsLyricDemo) return;
        try
        {
            if (_haloPixelBarService.SongKey is not { } key) { ScoreStatus = "请先加载可识别的歌曲。"; return; }
            switch (action)
            {
                case "Save":
                    BindScore();
                    if (_draftSong != key)
                    {
                        ScoreStatus = "播放器已切歌，未覆盖新歌曲。请先载入本曲或重置编排。";
                        return;
                    }
                    _haloPixelBarService.StoreScore(key, new(Rhythm, Settings.SmoothMusicLight, _cues, FadeTime, GapArt));
                    ScoreStatus = "已按当前播放器歌曲保存到本机，未保存封面和作品。";
                    break;
                case "Load":
                    var saved = _haloPixelBarService.ReadScore(key);
                    if (saved == null) { ScoreStatus = "当前歌曲没有有效编排。"; return; }
                    if (key != _haloPixelBarService.SongKey) { ScoreStatus = "播放器已切歌，请重试。"; return; }
                    _draftSong = key;
                    _boundScore = true;
                    SetMarkers(saved.Cues);
                    FadeTime = saved.Transition;
                    GapArt = saved.Gap;
                    ApplyRhythm(KeepBeat(saved.Rhythm));
                    MusicLightMode = saved.Smooth ? 0 : 1;
                    ScoreStatus = "已载入本曲编排并更新通用律动偏好，未开始跟随。";
                    break;
                case "Delete":
                    _haloPixelBarService.StoreScore(key, null);
                    ScoreStatus = "已删除本曲记录，当前草稿保留。";
                    break;
            }
        }
        catch (Exception) { ScoreStatus = "本机记录不可用，或歌曲已切换。"; }
    }
}
