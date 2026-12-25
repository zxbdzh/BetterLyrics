using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Interfaces.Providers;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    private HaloLayouts _layouts = new();
    private HaloScene _scene;
    private (int Column, int Item)? _previewMember;
    private readonly List<(HaloScene Scene, HaloRow? Row, bool Trial)> _history = [];
    internal HaloLayoutEdit Editor { get; private set; } = null!;
    internal event Action? LayoutChanged;
    [ObservableProperty] public partial bool SharePhase { get; set; }
    private int _workspaceIndex;
    public bool NormalView => WorkspaceIndex == 0;
    public bool ShowDraftTools => !NormalView;
    public bool EditingLayout => WorkspaceIndex == 1;
    [ObservableProperty] public partial bool EditingFrame { get; private set; }
    internal int VisibleLayoutItem(int column) => EditingFrame ? _trial?.Board.VisibleItem(column) ?? 0 : 0;
    public bool ViewingSources => WorkspaceIndex == 2;
    private bool ResumeEditor => ViewingSources && Editor != null;
    public string WorkspaceBackLabel => ResumeEditor ? "返回布局编辑" : "返回控制台";
    [RelayCommand]
    private void ReturnWorkspace() => WorkspaceIndex = ResumeEditor ? 1 : 0;
    public bool ShowWorkspace => !ViewingSources;
    public bool ShowClips => HasClips && NormalView;
    public bool OldClock => ClockSource && _layouts.Get(IsTrialNight ? HaloScene.Night : HaloScene.Day) == null;
    public bool CustomClock => ClockSource && !OldClock;
    public string[] LayoutScenes { get; } = ["白天", "夜间", "间奏与尾奏", "纯音乐与暂无歌词"];
    public string[] LayoutPresets => HaloLayout.Presets;
    // 按钮文案与实际打开的布局共用片段映射，避免纯音乐误标为间奏。
    private HaloScene TargetScene => TrialScene switch
    {
        4 => HaloScene.Night,
        1 when TrialClip == 3 => HaloScene.Instrumental,
        2 when TrialClip == 2 => HaloScene.Instrumental,
        2 when TrialClip == 1 => HaloScene.Gap,
        1 or 0 => HaloScene.Gap,
        _ => HaloScene.Day
    };
    public string EditLayoutLabel => $"编辑{LayoutScenes[(int)TargetScene]}布局";
    public int LayoutIndex
    {
        get => (int)_scene;
        set
        {
            if (!EditingLayout || value is < 0 or > 3 || value == LayoutIndex) return;
            OpenLayout((HaloScene)value);
        }
    }

    internal int DefaultSeconds => _scene == HaloScene.Gap ? 4 : _scene == HaloScene.Instrumental ? 5
        : _scene == HaloScene.Day ? DayRotationSeconds : NightRotationSeconds;
    internal bool CanUndoLayout => _history.Any(x => x.Scene == _scene);
    internal string UndoTrialLabel
    {
        get
        {
            int at = _history.FindLastIndex(x => x.Scene == _scene && x.Trial);
            if (at < 0) return "";
            int steps = _history.Skip(at + 1).Count(x => x.Scene == _scene);
            return steps == 0 ? "撤销试用" : $"撤销试用及后续 {steps} 步";
        }
    }
    internal bool OriginalLayout => _layouts.Get(_scene) == null;
    internal string? LayoutError => LayoutIssue(_layouts);
    public bool LayoutValid => LayoutError == null;

    private string? LayoutIssue(HaloLayouts layouts)
    {
        foreach (var scene in Enum.GetValues<HaloScene>())
            if (layouts.Get(scene) is { } row && HaloLayout.Error(row, scene) is { } issue)
                return LayoutScenes[(int)scene] + " · " + issue;
        return null;
    }

    private HaloRow Editable(HaloScene scene) => _layouts.Get(scene) ?? HaloLayout.Default(scene, Draft);

    private void LoadLayouts(HaloProfile profile)
    {
        _layouts = profile.Layouts;
        SharePhase = profile.SharePhase;
        _history.Clear();
        if (EditingLayout) Editor = new(Editable(_scene));
        RefreshLayout();
    }

    private void RefreshLayout()
    {
        OnPropertyChanged(nameof(OldClock));
        OnPropertyChanged(nameof(CustomClock));
        OnPropertyChanged(nameof(LayoutValid));
        OnPropertyChanged(nameof(ShowDraftHint));
        OnPropertyChanged(nameof(DraftStatus));
        if (EditingLayout) LayoutChanged?.Invoke();
    }

    public int WorkspaceIndex
    {
        get => _workspaceIndex;
        set
        {
            if (value is < 0 or > 2 || value == _workspaceIndex) return;
            bool resume = ResumeEditor;
            CancelConfirm();
            MoreOpen = LabOpen = AddInfo = Comparing = false;
            EditingFrame = false;
            _workspaceIndex = value;
            if (value == 0) LiveLayout = false;
            _rendered = null;
            foreach (var name in new[] { nameof(WorkspaceIndex), nameof(NormalView), nameof(ShowDraftTools), nameof(EditingLayout),
                nameof(ViewingSources), nameof(WorkspaceBackLabel), nameof(ShowWorkspace), nameof(ShowClips), nameof(ShowAddInfo), nameof(ShowMain),
                nameof(ShowDraftHint), nameof(DraftStatus) })
                OnPropertyChanged(name);

            if (ViewingSources)
            {
                _nextHerdrCheck = 0;
                RefreshSources(selectFile: true);
            }
            else if (EditingLayout)
            {
                // 临时查看数据授权后回到同一项，保留定格位置。
                if (resume)
                {
                    RefreshLayout();
                    RenderTrial(Environment.TickCount64);
                }
                else OpenLayout(TargetScene);
            }
            else if (NormalView)
            {
                Editor = null!;
                _previewMember = null;
                ChangesOpen = false;
                if (_statusTimer == null) return;
                UpdateTrialControls();
                RenderTrial(Environment.TickCount64);
            }
        }
    }

    [RelayCommand]
    private void SwitchWorkspace(string index)
    {
        if (int.TryParse(index, out var value)) WorkspaceIndex = value;
    }

    private void OpenLayout(HaloScene scene)
    {
        _scene = scene;
        Editor = new(Editable(scene));
        OnPropertyChanged(nameof(LayoutIndex));
        RefreshLayout();
        TryLayout();
    }

    [RelayCommand]
    private void TryLayout()
    {
        if (!EditingLayout) return;
        _pausedSince = 0;
        LabOpen = _auto = _testingLight = Following = Frozen = false;
        TrialPane = 0;
        TrialScene = _scene switch { HaloScene.Day => 3, HaloScene.Night => 4, _ => 1 };
        // 日夜列表只有两项。先清除旧选择并换源，再定位纯音乐的第 4 项。
        TrialClip = -1;
        UpdateTrialControls();
        TrialClip = _scene switch { HaloScene.Gap => 1, HaloScene.Instrumental => 3, _ => 0 };
        SelectSample(TrialScene, TrialClip);
        // 纯音乐先读完曲名。试排直接进入自定义行，仍能拖回片头。
        if (_scene == HaloScene.Instrumental) _position = _from = 4000;
        _source = LayoutScenes[LayoutIndex] + " · 示例数据";
        RenderTrial(_lastTick);
    }

    private void PreviewMember(HaloLayoutEdit? edit)
    {
        _previewMember = edit?.Group.Items.Length > 1 ? (edit.Column, edit.Index) : null;
        if (_previewMember != null) Frozen = true;
    }
    internal void SelectLayoutItem(int column, int item = 0)
    {
        Editor = new(Editor.Row, column, item);
        PreviewMember(Editor);
        RenderTrial(Environment.TickCount64);
        LayoutChanged?.Invoke();
    }

    internal void EditLayout(HaloLayoutEdit edit)
    {
        if (HaloLayout.Same(edit.Row, Editor.Row))
        {
            SelectLayoutItem(edit.Column, edit.Index);
            return;
        }
        SetLayout(edit.Row, edit);
    }

    private void SetLayout(HaloRow? row, HaloLayoutEdit? edit = null, bool trial = false, bool undo = false, HaloScene? target = null)
    {
        // 成功编辑或撤销后清掉旧的文件错误，保留同一位置显示的设备通知。
        if (_layoutErrorNotice) Notice = "";
        var scene = target ?? _scene;
        var old = _layouts.Get(scene);
        if (!undo && !HaloLayout.Same(row, old))
        {
            if (_history.Count >= 40) _history.RemoveAt(0);
            _history.Add((scene, old, trial));
        }
        _layouts = _layouts.Set(scene, row);
        // 数据来源页可绑定另一套布局，不切换正在编辑的场景或轮播成员。
        if (ViewingSources)
        {
            if (Editor != null && scene == _scene) Editor = Editor with { Row = row! };
        }
        else
        {
            Editor = edit ?? new(Editable(_scene));
            PreviewMember(edit);
        }
        MarkDraft();
        RefreshLayout();
        if (ViewingSources) return;
        if (trial) TryLayout();
        else RenderTrial(Environment.TickCount64);
    }

    internal void UndoLayout(bool trial)
    {
        int at = _history.FindLastIndex(x => x.Scene == _scene && (!trial || x.Trial));
        if (at < 0) return;
        var row = _history[at].Row;
        for (int i = _history.Count - 1; i >= at; i--)
            if (_history[i].Scene == _scene) _history.RemoveAt(i);
        SetLayout(row, undo: true);
    }

    internal void RestoreLayout() => SetLayout(null);
    internal void UsePreset(int index) => SetLayout(HaloLayout.Preset(index), trial: true);
    internal void CopyLayout(int index)
    {
        if (index == LayoutIndex || index is < 0 or > 3) return;
        // 跨场景与导入都只复制排版，新的外部组件须由用户在目标位置绑定。
        var row = Editable((HaloScene)index);
        if (HaloLayout.Error(row, HaloScene.Gap) != null) { ShowNotice("请先修正来源布局", layoutError: true); return; }
        SetLayout(HaloLayout.Import(HaloLayout.Export(row))!, trial: true);
    }

    [RelayCommand]
    private async Task LayoutFileAsync(string action)
    {
        bool fromSources = ViewingSources && action == "Bind";
        var fileSlot = fromSources ? SelectedFileSlot : null;
        if (!EditingLayout && fileSlot == null) return;
        var selection = fileSlot?.Slot ?? Editor;
        try
        {
            var picker = Ioc.Default.GetRequiredService<IFilePickerProvider>();
            if (action == "Export")
            {
                if (HaloLayout.Error(selection.Row, _scene) != null) { ShowNotice("请先修正当前布局", layoutError: true); return; }
                var (_, path) = await picker.PickSaveFileAsync(new Dictionary<string, IList<string>>
                    { ["花再布局"] = [".halolayout"] }, "Halo", WindowType.SettingsWindow);
                if (string.IsNullOrEmpty(path)) return;
                await File.WriteAllTextAsync(path, HaloLayout.Export(selection.Row));
                ShowNotice("已导出排版，不含数据、路径和授权");
                return;
            }
            bool bind = action == "Bind";
            var (_, file) = await picker.PickSingleFileAsync([bind ? ".json" : ".halolayout"], WindowType.SettingsWindow);
            if (string.IsNullOrEmpty(file)) return;
            if (fromSources ? !ViewingSources || !ReferenceEquals(fileSlot, SelectedFileSlot)
                : !EditingLayout || !ReferenceEquals(selection, Editor)) return;
            if (bind)
            {
                if (selection.Item.Part != HaloPart.External || !HaloLayout.LocalJson(file))
                { ShowNotice("请选择本机磁盘上的 JSON 文件", layoutError: true); return; }
                if (fileSlot != null) BindFile(fileSlot, file);
                else EditLayout(selection.Replace(selection.Item with { Path = file }));
                return;
            }
            var buffer = new byte[65537];
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            int size = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            if (!EditingLayout || !ReferenceEquals(selection, Editor)) return;
            var row = size < buffer.Length ? HaloLayout.Import(new UTF8Encoding(false, true).GetString(buffer, 0, size)) : null;
            if (row == null) { ShowNotice("布局文件无效或超过 64 KB，已保留草稿", layoutError: true); return; }
            SetLayout(row, trial: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            ShowNotice("无法读取或保存布局，请检查文件和访问权限", layoutError: true);
        }
    }
}
