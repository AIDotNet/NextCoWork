using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ncw.Client.Actions;
using Ncw.Client.Services;
using Ncw.Client.Stores;
using Ncw.Core.Domain;

namespace Ncw.Client.ViewModels;

/// <summary>主工作区 Diff 标签页的来源(Client 不产出界面文字,由视图按语言翻译)。</summary>
public enum DiffTabOrigin
{
    GitWorkingTree,
    GitStaged,
    Review,
}

/// <summary>工作区标签种类。</summary>
public enum WorkspaceTabKind
{
    Session,
    File,
    Diff,
}

/// <summary>在主工作区打开一个 Diff 标签页的入口(由 <see cref="WorkspaceViewModel"/> 实现)。</summary>
public interface IDiffTabHost
{
    void OpenDiff(ProjectRef project, string key, DiffTabOrigin origin, DiffViewModel diff);
}

/// <summary>主工作区里打开的一张 Diff 标签页内容(纯 UI 状态,不进 Store)。</summary>
public sealed partial class DiffTabViewModel(ProjectRef project, string key, DiffTabOrigin origin, DiffViewModel diff, Action<ProjectRef, string>? openFile = null) : ObservableObject
{
    public ProjectRef Project { get; } = project;

    public string Key { get; } = key;

    public DiffTabOrigin Origin { get; } = origin;

    [ObservableProperty] public partial DiffViewModel Diff { get; set; } = diff;

    public string Path => Diff.Path;

    public string Name => Diff.Name;

    public string Directory => Path.LastIndexOf('/') is > 0 and var i ? Path[..i] : "";

    public bool HasDirectory => Directory.Length > 0;

    public bool CanOpenFile => openFile is not null;

    [RelayCommand]
    private void OpenFile() => openFile?.Invoke(Project, Path);
}

/// <summary>
/// 栏 3 顶部的标签栏。标签有三种:会话标签、文件标签(点文件树 / 搜索结果里的文件,在这里打开预览与简易编辑)、Diff 标签(从 Git / 改动审查展开到主工作区宽屏对比)。
/// 「打开了哪些标签、哪个文件/Diff 标签是当前的」是纯 UI 状态,按项目各记一份;会话标签的标题、运行状态都从 Store 读,选中哪个会话是 <see cref="ClientStores.Selection"/> 的事实。
/// 文件与 Diff 标签的内容在设备上(设备是真源),不进 Store。
/// 当前标签的规则:有当前文件/Diff 标签就是它;否则是选中的会话。选中了别的会话(项目面板、新建会话等任何入口)就让位给会话。
/// </summary>
public sealed partial class WorkspaceViewModel : ObservableObject, IFileTabHost, IDiffTabHost
{
    private readonly ClientStores _stores;
    private readonly SessionActions? _sessions;
    private readonly IFilesCommands? _files;
    private readonly Func<IDialogService>? _dialogs;
    private readonly Func<IInspectorText>? _text;
    private readonly Func<ILocalFiles>? _local;
    private readonly Dictionary<ProjectRef, List<TabKey>> _open = [];
    private readonly Dictionary<ProjectRef, Dictionary<string, FilePreviewViewModel>> _filesOf = [];
    private readonly Dictionary<ProjectRef, Dictionary<string, DiffTabViewModel>> _diffsOf = [];
    private readonly Dictionary<ProjectRef, TabKey> _activeOverlay = [];
    private (ProjectRef? Project, string? SessionId) _lastSelection;

    private readonly record struct TabKey(WorkspaceTabKind Kind, string Id);

    public WorkspaceViewModel(ClientStores stores, SessionActions? sessions = null, IFilesCommands? files = null,
        Func<IDialogService>? dialogs = null, Func<IInspectorText>? text = null, Func<ILocalFiles>? local = null)
    {
        _stores = stores;
        _sessions = sessions;
        _files = files;
        _dialogs = dialogs;
        _text = text;
        _local = local;
        stores.Selection.Changed += Refresh;
        stores.Workspace.Changed += Refresh;
        Refresh();
    }

    public ObservableCollection<WorkspaceTabViewModel> Tabs { get; } = [];

    [ObservableProperty] public partial WorkspaceTabViewModel? ActiveTab { get; private set; }

    /// <summary>当前的文件标签的内容;null = 当前不是文件标签。</summary>
    [ObservableProperty] public partial FilePreviewViewModel? ActiveFile { get; private set; }

    /// <summary>当前的 Diff 标签的内容;null = 当前不是 Diff 标签。</summary>
    [ObservableProperty] public partial DiffTabViewModel? ActiveDiff { get; private set; }

    // ───────────────────────── 打开 / 激活 / 关闭 ─────────────────────────

    /// <summary>路径段点击时,交给文件树展开并选中对应项目路径。</summary>
    public Action<ProjectRef, string>? RevealRequested { get; set; }

    /// <summary>引用文件时,交给当前会话的输入框追加路径。</summary>
    public Action<ProjectRef, string>? ReferenceRequested { get; set; }

    /// <summary>当前项目是否有可接受文件引用的会话。</summary>
    public Func<ProjectRef, bool>? CanReferenceRequested { get; set; }

    /// <summary>会话可用性发生变化时,同步所有项目的文件引用按钮。</summary>
    public void RefreshReferenceAvailability()
    {
        foreach (var files in _filesOf.Values)
        {
            foreach (var file in files.Values)
            {
                file.RefreshReferenceAvailability();
            }
        }
    }

    /// <summary>程序化打开文件固定为常驻标签,已经打开时激活并固定。</summary>
    public Task OpenAsync(ProjectRef project, string path, int? line = null) => OpenCoreAsync(project, path, line, false);

    /// <summary>单击文件树打开临时预览;每个项目至多一个,不会替换编辑中的文件。</summary>
    public Task OpenPreviewAsync(ProjectRef project, string path, int? line = null) => OpenCoreAsync(project, path, line, true);

    /// <summary>把临时预览固定为常驻标签。</summary>
    public void PinFile(ProjectRef project, string path)
    {
        _filesOf.GetValueOrDefault(project)?.GetValueOrDefault(path)?.PinCommand.Execute(null);
    }

    /// <summary>返回项目当前选中的会话,但不关闭打开的文件/Diff 标签。</summary>
    public void ShowConversation(ProjectRef project)
    {
        _activeOverlay.Remove(project);
        Refresh();
    }

    /// <summary>在主工作区打开或激活一张 Diff 标签页(默认宽屏并排模式)。</summary>
    public void OpenDiff(ProjectRef project, string key, DiffTabOrigin origin, DiffViewModel diff)
    {
        if (!_diffsOf.TryGetValue(project, out var diffs))
        {
            _diffsOf[project] = diffs = [];
        }

        if (!_open.TryGetValue(project, out var list))
        {
            _open[project] = list = [];
        }

        if (diffs.TryGetValue(key, out var existing))
        {
            existing.Diff = diff;
        }
        else
        {
            diffs[key] = new DiffTabViewModel(project, key, origin, diff, _files is null ? null : (p, path) => _ = OpenAsync(p, path));
        }

        var tabKey = new TabKey(WorkspaceTabKind.Diff, key);
        if (!list.Contains(tabKey))
        {
            list.Add(tabKey);
        }

        _activeOverlay[project] = tabKey;
        Refresh();
    }

    private async Task OpenCoreAsync(ProjectRef project, string path, int? line, bool isPreview)
    {
        if (_files is null)
        {
            return;
        }

        if (!_filesOf.TryGetValue(project, out var files))
        {
            _filesOf[project] = files = [];
        }

        if (!_open.TryGetValue(project, out var list))
        {
            _open[project] = list = [];
        }

        var created = false;
        var insertAt = list.Count;
        if (!files.TryGetValue(path, out var preview))
        {
            if (isPreview && files.Values.FirstOrDefault(f => f.IsPreview) is { } previous)
            {
                if (previous.IsDirty || previous.IsEditing)
                {
                    previous.PinCommand.Execute(null);
                }
                else
                {
                    insertAt = list.IndexOf(new TabKey(WorkspaceTabKind.File, previous.Path));
                    RemoveFile(project, previous.Path);
                }
            }

            preview = new FilePreviewViewModel(_files, project, path, CanWrite(project), line, _local, LocalRoot(project))
            {
                IsPreview = isPreview,
                RevealRequested = (p, target) => RevealRequested?.Invoke(p, target),
                ReferenceRequested = (p, target) =>
                {
                    ReferenceRequested?.Invoke(p, target);
                    ShowConversation(p);
                },
                CanReferenceRequested = p => ReferenceRequested is not null && CanReferenceRequested?.Invoke(p) == true,
            };
            files[path] = preview;
            created = true;
        }
        else if (!isPreview)
        {
            preview.PinCommand.Execute(null);
        }

        var key = new TabKey(WorkspaceTabKind.File, path);
        if (!list.Contains(key))
        {
            list.Insert(Math.Clamp(insertAt, 0, list.Count), key);
        }

        _activeOverlay[project] = key;
        Refresh();
        if (created)
        {
            await preview.LoadAsync().ConfigureAwait(true);
        }
    }

    /// <summary>文件被重命名 / 删除:它(或它下面的文件)的标签直接关掉,不再询问(文件已经不在了)。</summary>
    public void CloseInside(ProjectRef project, string path)
    {
        if (!_filesOf.TryGetValue(project, out var files))
        {
            return;
        }

        var doomed = files.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToList();
        foreach (var p in doomed)
        {
            RemoveFile(project, p);
        }

        if (doomed.Count > 0)
        {
            Refresh();
        }
    }

    [RelayCommand]
    private void Activate(WorkspaceTabViewModel tab)
    {
        if (_stores.Selection.State.Project is not { } project)
        {
            return;
        }

        if (tab.IsFile)
        {
            _activeOverlay[project] = new TabKey(WorkspaceTabKind.File, tab.Path!);
            Refresh();
            return;
        }

        if (tab.IsDiff)
        {
            _activeOverlay[project] = new TabKey(WorkspaceTabKind.Diff, tab.Diff!.Key);
            Refresh();
            return;
        }

        _activeOverlay.Remove(project);
        _sessions?.Open(project, tab.SessionId!);
        Refresh();
    }

    [RelayCommand]
    private async Task CloseAsync(WorkspaceTabViewModel tab)
    {
        if (_stores.Selection.State.Project is not { } project || !_open.TryGetValue(project, out var list))
        {
            return;
        }

        if (tab.IsFile)
        {
            if (tab.File is { IsDirty: true } && !await ConfirmDiscardAsync().ConfigureAwait(true))
            {
                return;
            }

            var fileKey = new TabKey(WorkspaceTabKind.File, tab.Path!);
            var wasActive = _activeOverlay.TryGetValue(project, out var active) && active == fileKey;
            var index = list.IndexOf(fileKey);
            RemoveFile(project, tab.Path!);
            if (wasActive)
            {
                ActivateNeighbor(project, list, index);
            }

            Refresh();
            return;
        }

        if (tab.IsDiff)
        {
            var diffKey = new TabKey(WorkspaceTabKind.Diff, tab.Diff!.Key);
            var wasActive = _activeOverlay.TryGetValue(project, out var active) && active == diffKey;
            var index = list.IndexOf(diffKey);
            RemoveDiff(project, tab.Diff.Key);
            if (wasActive)
            {
                ActivateNeighbor(project, list, index);
            }

            Refresh();
            return;
        }

        var selectedId = _stores.Selection.State.SessionId;
        var sessionKey = new TabKey(WorkspaceTabKind.Session, tab.SessionId!);
        var sessionIndex = list.IndexOf(sessionKey);
        list.Remove(sessionKey);
        if (tab.SessionId == selectedId)
        {
            // 关掉选中的会话:有文件/Diff 标签在前台时只是不再选中会话;否则前台移到旁边的标签
            if (_activeOverlay.ContainsKey(project))
            {
                _sessions?.Deselect(project);
            }
            else
            {
                ActivateNeighbor(project, list, sessionIndex);
            }
        }

        Refresh();
    }

    /// <summary>关掉前台标签之后,前台交给原来位置上的邻居;一个标签也不剩就不再选中会话。</summary>
    private void ActivateNeighbor(ProjectRef project, List<TabKey> list, int index)
    {
        _activeOverlay.Remove(project);
        if (list.Count == 0)
        {
            _sessions?.Deselect(project);
            return;
        }

        var next = list[Math.Clamp(index, 0, list.Count - 1)];
        if (next.Kind is WorkspaceTabKind.File or WorkspaceTabKind.Diff)
        {
            _activeOverlay[project] = next;
        }
        else
        {
            _sessions?.Open(project, next.Id);
        }
    }

    private void RemoveFile(ProjectRef project, string path)
    {
        var key = new TabKey(WorkspaceTabKind.File, path);
        if (_open.TryGetValue(project, out var list))
        {
            list.Remove(key);
        }

        _filesOf.GetValueOrDefault(project)?.Remove(path);
        if (_activeOverlay.TryGetValue(project, out var active) && active == key)
        {
            _activeOverlay.Remove(project);
        }
    }

    private void RemoveDiff(ProjectRef project, string keyId)
    {
        var key = new TabKey(WorkspaceTabKind.Diff, keyId);
        if (_open.TryGetValue(project, out var list))
        {
            list.Remove(key);
        }

        _diffsOf.GetValueOrDefault(project)?.Remove(keyId);
        if (_activeOverlay.TryGetValue(project, out var active) && active == key)
        {
            _activeOverlay.Remove(project);
        }
    }

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (_dialogs is null || _text is null)
        {
            return true;
        }

        var text = _text();
        return await _dialogs().ConfirmAsync(text.DiscardTitle, text.DiscardMessage, text.DiscardLabel).ConfigureAwait(true);
    }

    // ───────────────────────── 项目属性 ─────────────────────────

    private bool CanWrite(ProjectRef project) =>
        _stores.Workspace.State.Devices.GetValueOrDefault(project.DeviceId)?.Role != "viewer";

    /// <summary>项目在本机设备的本机环境里才有本机根目录(「显示 / 用默认程序打开」才有意义)。</summary>
    private string? LocalRoot(ProjectRef project)
    {
        var workspace = _stores.Workspace.State;
        var device = workspace.Devices.GetValueOrDefault(project.DeviceId);
        return device is { Kind: DeviceKind.Local } && workspace.Projects.TryGetValue(project, out var info) && info.Environment == EnvironmentKind.Local ? info.Path : null;
    }

    // ───────────────────────── 派生 ─────────────────────────

    private void Refresh()
    {
        var selection = _stores.Selection.State;
        var workspace = _stores.Workspace.State;
        if (selection.Project is not { } project)
        {
            _lastSelection = (null, null);
            Tabs.Clear();
            ActiveTab = null;
            ActiveFile = null;
            ActiveDiff = null;
            return;
        }

        if (!_open.TryGetValue(project, out var list))
        {
            _open[project] = list = [];
        }

        // 选中了另一个会话(任何入口):文件/Diff 标签让位给它
        if (selection.SessionId is { } current && (_lastSelection.Project, _lastSelection.SessionId) != (project, current) && _lastSelection.Project == project)
        {
            _activeOverlay.Remove(project);
        }

        _lastSelection = (project, selection.SessionId);

        // 选中的会话一定有标签;设备上已经删掉的会话(列表里没有了)不再有标签。文件/Diff 标签不受设备会话列表影响
        if (selection.SessionId is { } selected && !list.Contains(new TabKey(WorkspaceTabKind.Session, selected)))
        {
            list.Add(new TabKey(WorkspaceTabKind.Session, selected));
        }

        var known = workspace.Sessions.Where(s => s.Project == project).ToDictionary(s => s.Id);
        if (known.Count > 0)
        {
            list.RemoveAll(k => k.Kind == WorkspaceTabKind.Session && k.Id != selection.SessionId && !known.ContainsKey(k.Id));
        }

        var files = _filesOf.GetValueOrDefault(project);
        var diffs = _diffsOf.GetValueOrDefault(project);
        TabKey? activeOverlay = _activeOverlay.TryGetValue(project, out var overlayKey) ? overlayKey : null;
        if (activeOverlay is { Kind: WorkspaceTabKind.File, Id: var fileId } && files?.ContainsKey(fileId) != true)
        {
            _activeOverlay.Remove(project);
            activeOverlay = null;
        }
        else if (activeOverlay is { Kind: WorkspaceTabKind.Diff, Id: var diffId } && diffs?.ContainsKey(diffId) != true)
        {
            _activeOverlay.Remove(project);
            activeOverlay = null;
        }

        if (files is not null)
        {
            foreach (var file in files.Values)
            {
                file.RefreshReferenceAvailability();
            }
        }

        var device = workspace.Devices.GetValueOrDefault(project.DeviceId);
        var connection = device?.Connection ?? DeviceConnection.Connecting;
        var tabs = new List<WorkspaceTabViewModel>();
        foreach (var key in list)
        {
            if (key.Kind == WorkspaceTabKind.File)
            {
                if (files?.GetValueOrDefault(key.Id) is { } file)
                {
                    tabs.Add(WorkspaceTabViewModel.ForFile(file, activeOverlay == key));
                }

                continue;
            }

            if (key.Kind == WorkspaceTabKind.Diff)
            {
                if (diffs?.GetValueOrDefault(key.Id) is { } diffTab)
                {
                    tabs.Add(WorkspaceTabViewModel.ForDiff(diffTab, activeOverlay == key));
                }

                continue;
            }

            var summary = known.GetValueOrDefault(key.Id);
            tabs.Add(WorkspaceTabViewModel.ForSession(
                key.Id,
                summary?.Title ?? _stores.Conversations.State.Sessions.GetValueOrDefault(new SessionRef(project.DeviceId, key.Id))?.Meta.Title ?? "",
                SessionActivityView.Of(key.Id, device?.Index, connection),
                activeOverlay is null && key.Id == selection.SessionId,
                summary?.Favorited ?? false,
                summary?.Archived ?? false));
        }

        if (!tabs.SequenceEqual(Tabs, TabComparer.Instance))
        {
            Tabs.Clear();
            foreach (var tab in tabs)
            {
                Tabs.Add(tab);
            }
        }

        ActiveTab = Tabs.FirstOrDefault(t => t.IsActive);
        ActiveFile = activeOverlay is { Kind: WorkspaceTabKind.File, Id: var af } ? files![af] : null;
        ActiveDiff = activeOverlay is { Kind: WorkspaceTabKind.Diff, Id: var ad } ? diffs![ad] : null;
    }

    private sealed class TabComparer : IEqualityComparer<WorkspaceTabViewModel>
    {
        public static readonly TabComparer Instance = new();

        public bool Equals(WorkspaceTabViewModel? x, WorkspaceTabViewModel? y) =>
            x is not null && y is not null && x.Key == y.Key && x.Kind == y.Kind && x.Title == y.Title && x.Activity == y.Activity
            && x.IsActive == y.IsActive && x.IsFavorite == y.IsFavorite && x.IsArchived == y.IsArchived && ReferenceEquals(x.File, y.File) && ReferenceEquals(x.Diff, y.Diff);

        public int GetHashCode(WorkspaceTabViewModel obj) => obj.Key.GetHashCode(StringComparison.Ordinal);
    }
}

/// <summary>
/// 标签栏上的一个标签:会话(<see cref="SessionId"/>)、文件(<see cref="File"/>)或 Diff(<see cref="Diff"/>)。
/// 文件标签的「有未保存的修改」点直接绑 <c>File.IsDirty</c>,所以输入时标签不用重建。
/// </summary>
public sealed class WorkspaceTabViewModel
{
    private WorkspaceTabViewModel(string key, WorkspaceTabKind kind, string title, bool isActive)
    {
        Key = key;
        Kind = kind;
        Title = title;
        IsActive = isActive;
    }

    public static WorkspaceTabViewModel ForSession(string sessionId, string title, SessionActivity activity, bool isActive, bool isFavorite = false, bool isArchived = false) =>
        new("s:" + sessionId, WorkspaceTabKind.Session, title, isActive) { SessionId = sessionId, Activity = activity, IsFavorite = isFavorite, IsArchived = isArchived };

    public static WorkspaceTabViewModel ForFile(FilePreviewViewModel file, bool isActive) =>
        new("f:" + file.Path, WorkspaceTabKind.File, file.Name, isActive) { File = file, Path = file.Path };

    public static WorkspaceTabViewModel ForDiff(DiffTabViewModel diff, bool isActive) =>
        new("d:" + diff.Key, WorkspaceTabKind.Diff, diff.Name, isActive) { Diff = diff, Path = diff.Path };

    /// <summary>标签的身份(会话、文件和 Diff 不会撞)。</summary>
    public string Key { get; }

    public WorkspaceTabKind Kind { get; }

    public string Title { get; }

    /// <summary>会话标签的会话 id;非会话标签为 null。</summary>
    public string? SessionId { get; private init; }

    /// <summary>文件/Diff 标签的项目相对路径;会话标签为 null。</summary>
    public string? Path { get; private init; }

    public FilePreviewViewModel? File { get; private init; }

    public DiffTabViewModel? Diff { get; private init; }

    public bool IsFile => Kind == WorkspaceTabKind.File;

    public bool IsDiff => Kind == WorkspaceTabKind.Diff;

    public bool IsSession => Kind == WorkspaceTabKind.Session;

    public bool IsSessionIdle => IsSession && !IsRunning && !IsUnknown;

    public SessionActivity Activity { get; private init; } = SessionActivity.Idle;

    public bool IsRunning => Activity == SessionActivity.Running;

    public bool IsUnknown => Activity == SessionActivity.Unknown;

    public bool IsFavorite { get; private init; }

    public bool IsArchived { get; private init; }

    public bool IsActive { get; }
}
