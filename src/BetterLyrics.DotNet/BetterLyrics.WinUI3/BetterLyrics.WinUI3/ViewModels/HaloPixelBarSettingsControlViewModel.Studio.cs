using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.WinUI3.Controls;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    [ObservableProperty] public partial int BrushIndex { get; set; }
    [ObservableProperty] public partial bool GhostFrames { get; set; } = true;
    [ObservableProperty] public partial int PaintZoom { get; set; } = 1;
    public double BoardWidth => 256 * (2 << Math.Clamp(PaintZoom, 0, 2));
    public double BoardHeight => BoardWidth / 8;
    partial void OnPaintZoomChanged(int value)
    {
        OnPropertyChanged(nameof(BoardWidth));
        OnPropertyChanged(nameof(BoardHeight));
    }
    [ObservableProperty] public partial int SheetRows { get; set; } = 1;
    [ObservableProperty] public partial int SheetColumns { get; set; } = 4;
    [ObservableProperty] public partial int Backdrop { get; set; } = 4;
    [ObservableProperty] public partial int Actors { get; set; } = 1;
    [ObservableProperty] public partial bool UseArtwork { get; set; }
    [ObservableProperty] public partial string Banner { get; set; } = "";
    [ObservableProperty] public partial int SceneSpeed { get; set; } = 1;
    [ObservableProperty] public partial string StudioHint { get; set; } = "";
    private (HaloPixelArt Art, int Index)? _copied;
    private (HaloPixelArt Art, int Index, HaloTool Tool, bool Invert)? _stroke;
    internal HaloPixels? Neighbor(int delta) => IsAnimation && _pausedFrames && GhostFrames &&
        (uint)(_index + delta) < _frames.Length ? _frames[_index + delta] : null;
    private bool CanDraw => IsAnimation && !PendingImport && !OpenArtCommand.IsRunning;

    internal bool StartStroke()
    {
        if (!CanDraw || _art == null || (uint)BrushIndex >= 6) return false;
        _pausedFrames = true;
        FrameAction = "播放";
        _stroke = (_art, _index, (HaloTool)BrushIndex, InvertArt);
        return true;
    }

    internal void EndStroke(IReadOnlyList<(int X, int Y)> path)
    {
        var stroke = _stroke;
        _stroke = null;
        if (stroke is not { } s || !CanDraw || _art != s.Art || _index != s.Index || !_pausedFrames || s.Invert != InvertArt) return;
        var art = s.Art.Paint(s.Index, s.Tool, path, s.Invert);
        if (art != _art) UseDraft(art, _index);
    }

    private void UseDraft(HaloPixelArt art, int index, string? name = null, int threshold = 128, bool invert = false)
    {
        RememberAnimation();
        if (name != null)
        {
            Threshold = threshold;
            InvertArt = invert;
            FrameInterval = art.Delay;
        }
        _art = art;
        _imageName = name ?? "像素画 · 未保存";
        _index = index;
        StudioHint = "";
        ShowEditedFrame();
    }

    [RelayCommand]
    private void Studio(string action)
    {
        if (!CanDraw) return;
        if (action == "Blank") { UseDraft(HaloPixelArt.Blank(), 0, "空白画布"); return; }
        if (action == "Compose")
        {
            if (Protocol.DisplayWidth(Banner) > 32 || Array.Exists(Banner.ToCharArray(), char.IsControl))
            { StudioHint = "文字最多 16 个汉字或 32 个半角字符。"; return; }
            if (UseArtwork && Actors > 0 && _art == null) { StudioHint = "请先打开角色帧。"; return; }
            if (Actors == 0 && Backdrop == 0 && string.IsNullOrWhiteSpace(Banner))
            { StudioHint = "请添加角色、背景或文字。"; return; }
            try
            {
                ComposeScene(CurrentRecipe());
            }
            catch (Exception) { StudioHint = "无法合成，请检查文字和角色设置。"; }
            return;
        }
        if (_art == null) { StudioHint = "请先新建或导入一份作品。"; return; }
        switch (action)
        {
            case "Copy": _copied = (_art, _index); StudioHint = $"已复制第 {_index + 1} 帧，可粘贴到另一帧。"; break;
            case "Paste" when _copied is { } slot: UseDraft(_art.Paste(_index, slot.Art, slot.Index), _index); break;
            case "Paste": StudioHint = "请先复制画面。"; break;
            case "Dither": UseDraft(_art.Dither(Threshold), _index); break;
            case "FlipX" or "FlipY" or "Clear": UseDraft(_art.Transform(_index, action), _index); break;
        }
    }

    // 同一场景调速或换背景时始终使用原角色，防止把上次合成的背景叠成新角色。
    private byte[]? _sceneSource;
    private sealed record SceneDraft(string Text, int Background, int Actors, int Speed, bool Custom, byte[]? Sprites);
    private SceneDraft CaptureScene() => new(Banner, Backdrop, Actors, SceneSpeed, UseArtwork, _sceneSource);
    private void RestoreScene(SceneDraft state)
    {
        InvalidateCheck();
        Banner = state.Text;
        Backdrop = state.Background;
        Actors = state.Actors;
        SceneSpeed = state.Speed;
        UseArtwork = state.Custom;
        _sceneSource = state.Sprites;
    }

    [ObservableProperty] public partial string CheckResult { get; set; } = "";
    private int _checkRevision;
    private void InvalidateCheck()
    {
        _checkRevision++;
        CheckResult = "";
    }

    private HaloSceneRecipe CurrentRecipe()
    {
        byte[]? sprites = null;
        if (UseArtwork && Actors > 0)
        {
            if (_art == null) throw new InvalidDataException();
            sprites = _sceneSource ?? HaloPixels.Encode(_art.Convert(Threshold, InvertArt), FrameInterval);
        }
        return new(1, Banner, (HaloScenery)Backdrop, Actors, SceneSpeed, FrameInterval, sprites);
    }

    private void ComposeScene(HaloSceneRecipe recipe)
    {
        var art = recipe.Render(HaloMatrixRenderer.Lettering);
        UseDraft(art, 0, "场景合成 · 未保存");
        _sceneSource = recipe.Sprites;
        Banner = recipe.Banner;
        Backdrop = (int)recipe.Background;
        Actors = recipe.Actors;
        SceneSpeed = recipe.Speed;
        FrameInterval = recipe.Interval;
        UseArtwork = recipe.Sprites != null;
        PlayFrame("Toggle");
    }

    [RelayCommand]
    private async Task RecipeAsync(string action)
    {
        if (!CanDraw) return;
        var generation = _generation;
        var art = _art;
        int revision = _checkRevision;
        var original = (Banner, Backdrop, Actors, SceneSpeed, FrameInterval, UseArtwork, Threshold, InvertArt);
        bool Current() => revision == _checkRevision && generation == _generation && CanDraw && art == _art &&
            original == (Banner, Backdrop, Actors, SceneSpeed, FrameInterval, UseArtwork, Threshold, InvertArt);
        try
        {
            if (action == "Check")
            {
                if (art == null) { StudioHint = "请先新建或打开作品。"; return; }
                StudioHint = "";
                CheckResult = "正在检查工程、GIF 和点阵…";
                var result = await Task.Run(() => HaloSceneRecipe.Check(art, original.FrameInterval, original.Threshold, original.InvertArt));
                if (revision == _checkRevision) CheckResult = result;
                return;
            }
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            if (action == "Save")
            {
                var data = CurrentRecipe().Save();
                var (_, path) = await picker.PickSaveFileAsync(new Dictionary<string, IList<string>> { ["花再场景配方"] = [".haloscene"] }, "Halo", WindowType.SettingsWindow);
                if (path == null || !Current()) return;
                await HaloLocalFile.SaveAsync(path, data);
                if (Current()) StudioHint = "已保存场景配方。";
            }
            else if (action == "Open")
            {
                var path = (await picker.PickSingleFileAsync([".haloscene"], WindowType.SettingsWindow)).path;
                if (path == null || !Current()) return;
                var scene = await Task.Run(() => { using var file = File.OpenRead(path); return HaloSceneRecipe.Open(file); });
                if (!Current()) return;
                ComposeScene(scene);
                StudioHint = "已打开配方，可调整参数后重新合成。";
            }
        }
        catch (Exception)
        {
            if (action == "Check")
            {
                if (revision == _checkRevision) CheckResult = "自检未通过，请检查作品和帧间隔。";
            }
            else if (Current()) StudioHint = "无法读写配方，请检查文件、角色和场景设置。";
        }
    }

    private HaloArtShelf _shelf = new();
    [ObservableProperty] public partial int ShelfIndex { get; set; }
    [ObservableProperty] public partial string WorkName { get; set; } = "我的作品";
    [ObservableProperty] public partial string ShelfHint { get; set; } = "";
    public string SlotTitle => _shelf[Math.Clamp(ShelfIndex, 0, 7)] is { } item
        ? $"{item.Name} · {item.Art.Count} 帧 × {item.Delay} ms" : "空槽位";
    private (int Index, string Action, HaloArtShelf.Artwork? Item)? _confirm;
    partial void OnShelfIndexChanged(int value)
    {
        _confirm = null;
        ShelfHint = "";
        OnPropertyChanged(nameof(SlotTitle));
    }

    [RelayCommand]
    private async Task ShelfAsync(string action)
    {
        if (!CanDraw || (uint)ShelfIndex >= HaloArtShelf.Size) return;
        int generation = _generation, slot = ShelfIndex;
        var old = _shelf[slot];
        var confirmed = _confirm == (slot, action, old);
        _confirm = null;
        ShelfHint = "";
        if (action == "Load")
        {
            if (old == null) { ShelfHint = "此槽为空。"; return; }
            UseDraft(old.Art, 0, old.Name, old.Threshold, old.Invert);
            FrameInterval = old.Delay;
            WorkName = old.Name;
            return;
        }
        if (action is "Store" or "Clear")
        {
            if (action == "Store" && _art == null) { ShelfHint = "请先创建作品。"; return; }
            if (old != null && !confirmed)
            {
                _confirm = (slot, action, old);
                ShelfHint = $"槽位 {slot + 1} 已有「{old.Name}」，再次点击确认{(action == "Clear" ? "清空" : "替换")}。";
                return;
            }
            if (!_shelf.Put(slot, action == "Clear" ? null : new(WorkName.Trim(), _art!, FrameInterval, Threshold, InvertArt), old))
            { ShelfHint = "请填写 1–32 字的作品名。"; return; }
            OnPropertyChanged(nameof(SlotTitle));
            ShelfHint = "已更新模拟槽位，保存素材册后可在下次打开。";
            return;
        }
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            if (action == "Save")
            {
                var (_, path) = await picker.PickSaveFileAsync(new Dictionary<string, IList<string>> { ["花再素材册"] = [".halokit"] }, "Halo", WindowType.SettingsWindow);
                if (path == null || generation != _generation) return;
                var data = _shelf.Save();
                await HaloLocalFile.SaveAsync(path, data);
                if (generation == _generation) ShelfHint = "已保存素材册。";
            }
            else if (action == "Open")
            {
                if (!confirmed && HasShelfContents())
                {
                    _confirm = (slot, action, old);
                    ShelfHint = "打开将替换本次素材册。请先保存，或再次点击继续。";
                    return;
                }
                var path = (await picker.PickSingleFileAsync([".halokit"], WindowType.SettingsWindow)).path;
                if (path == null || generation != _generation) return;
                var loaded = await Task.Run(() => { using var file = File.OpenRead(path); return HaloArtShelf.Open(file); });
                if (generation != _generation) return;
                _shelf = loaded;
                OnPropertyChanged(nameof(SlotTitle));
                ShelfHint = "已打开素材册，选择槽位后可取出编辑。";
            }
        }
        catch (Exception) { if (generation == _generation) ShelfHint = "无法读写素材册，已保留当前内容。"; }
    }

    private bool HasShelfContents()
    {
        for (int i = 0; i < HaloArtShelf.Size; i++) if (_shelf[i] != null) return true;
        return false;
    }
}
