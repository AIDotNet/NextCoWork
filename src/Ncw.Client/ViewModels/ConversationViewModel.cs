using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ncw.Client.Actions;
using Ncw.Client.Services;
using Ncw.Client.Stores;
using Ncw.Client.Transcript;
using Ncw.Core.Domain;
using Ncw.Protocol.Methods;

namespace Ncw.Client.ViewModels;

/// <summary>
/// 当前打开的会话(栏 3 的内容):转录、待办、目标条、输入框。
/// 一切事实都从 <see cref="ClientStores"/> 读(会话镜像、Run、交互、子代理、目标、模型候选),这里只在 Store 变化后重新派生
/// (<see cref="TranscriptBuilder"/>)并按行 key 对齐到已有的行视图模型上;ViewModel 不订阅任何协议事件。
/// 本类持有的只有纯 UI 状态:展开 / 折叠、草稿、「已在另一台设备上处理」的提示。
/// </summary>
public sealed partial class ConversationViewModel : ObservableObject
{
    private readonly ClientStores _stores;
    private readonly IConversationCommands _commands;
    private readonly SubagentActions? _subagents;
    private readonly GoalActions? _goals;
    private readonly IMessageCommands? _messages;
    private readonly IImageSource? _images;
    private readonly AttachmentActions? _mediaAttachments;
    private readonly IGitCommands? _git;
    private readonly IWorkflowCommands? _workflows;
    private SessionRef? _workflowsLoadedFor;
    private readonly TimeProvider _clock;
    private readonly Ncw.Client.Widgets.WidgetHostContext? _widgets;
    private string _lastUserText = "";
    private SessionRef? _session;

    /// <summary>上一次派生转录用的输入指纹和结果:输入没变(按引用)就不重新派生(<see cref="TranscriptBuilder.Inputs"/>)。</summary>
    private TranscriptBuilder.Inputs? _lastInputs;
    private ImmutableArray<TranscriptRow> _lastRows = [];

    // 退场动画(docs/design/03 §13.11):Rows 属于哪个会话(换会话时移出的行直接消失),以及「用户刚确认删除」的时间窗
    private SessionRef? _rowsSession;
    private DateTimeOffset _deleteExitUntil = DateTimeOffset.MinValue;

    /// <summary>删除请求返回之后,还要等多久把镜像里随之消失的行当成「被删掉的」(删除事件可能晚于请求结果到达)。</summary>
    internal static readonly TimeSpan DeleteExitWindow = TimeSpan.FromSeconds(3);
    private bool _forceRebuild;
    private string? _pendingFocus;

    /// <summary>空会话为哪个会话拉过一次 git 概览(每个空会话最多拉一次,见 <see cref="RefreshEmptyContext"/>)。</summary>
    private SessionRef? _gitProbed;

    private DateTimeOffset? _runStartedAt;

    /// <summary>当前会话已主动附着过的 Run(排队续跑 / 目标续跑 / 后台报告 / 定时任务 / 其他控制端发起的 Run),避免每次刷新重复调用。</summary>
    private readonly ConcurrentDictionary<RunRef, byte> _watchedRuns = [];

    public ConversationViewModel(ClientStores stores, IConversationCommands commands, SubagentActions? subagents = null, GoalActions? goals = null, TimeProvider? clock = null, IComposerLookups? lookups = null,
        AttachmentTrayViewModel? attachments = null, Ncw.Client.Widgets.WidgetHostContext? widgets = null, IMessageCommands? messages = null, IImageSource? images = null, IGitCommands? git = null,
        IWorkflowCommands? workflows = null, AttachmentActions? mediaAttachments = null)
    {
        _messages = messages;
        _git = git;
        _images = images;
        _mediaAttachments = mediaAttachments;
        _widgets = widgets;
        _workflows = workflows;
        _stores = stores;
        _commands = commands;
        _subagents = subagents;
        _goals = goals;
        _clock = clock ?? TimeProvider.System;
        Composer = new ComposerViewModel(commands, lookups, attachments: attachments, goals: goals);
        Composer.ProviderSettingsRequested += () => ProviderSettingsRequested?.Invoke();
        Composer.SettingsRequested += () => SettingsRequested?.Invoke();
        Composer.NewSessionRequested += () => NewSessionRequested?.Invoke();
        stores.Conversations.Changed += Refresh;
        stores.Selection.Changed += Refresh;
        stores.Workspace.Changed += Refresh;
        stores.Providers.Changed += Refresh;
        stores.ProjectSettings.Changed += Refresh;
        stores.Git.Changed += RefreshEmptyContext;
        Refresh();
    }

    public ComposerViewModel Composer { get; }

    /// <summary>工作区文件标签宿主(装配时由外壳设成 <see cref="WorkspaceViewModel"/>,工具卡片点击可直达文件标签)。</summary>
    public IFileTabHost? FileTabs { get; set; }

    /// <summary>转录的行(按 key 对齐,原地更新)。视图用虚拟化的列表显示。</summary>
    public ObservableCollection<RowViewModel> Rows { get; } = [];

    /// <summary>别的设备抢先处理了的交互(纯 UI 提示,用户关掉就没了)。</summary>
    public ObservableCollection<HandledNotice> Notices { get; } = [];

    [ObservableProperty] public partial bool HasSession { get; private set; }

    [ObservableProperty] public partial string Title { get; private set; } = "";

    /// <summary>已经选中了会话但它的快照还没到(订阅中)。</summary>
    [ObservableProperty] public partial bool IsLoading { get; private set; }

    /// <summary>这个会话还有更早的消息未拉取(<see cref="SessionView.HasMore"/>)。</summary>
    [ObservableProperty] public partial bool HasMoreHistory { get; private set; }

    /// <summary>正在拉取更早的一页历史消息。</summary>
    [ObservableProperty] public partial bool IsLoadingEarlier { get; private set; }

    /// <summary>设备断开:运行中的东西状态未知(规则 7),界面显示「连接中…」,不判结束、不继续计时。</summary>
    [ObservableProperty] public partial bool IsDeviceUnknown { get; private set; }

    [ObservableProperty] public partial bool IsRunning { get; private set; }

    /// <summary>
    /// 消息工具条的编辑 / 分支 / 删除能不能用:接了 <see cref="MessageActions"/>、设备连着(断开时状态未知,规则 7)、会话没有 Run 在跑(设备会拒绝改写历史)、
    /// 角色不是只读。复制不受它限制。
    /// </summary>
    [ObservableProperty] public partial bool CanEditHistory { get; private set; }

    /// <summary>消息操作失败的稳定 key(<see cref="MessageErrorKeys"/>),界面翻译;null = 没有错误。用户关掉或下一次操作开始时清掉。</summary>
    [ObservableProperty] public partial string? MessageError { get; private set; }

    public bool HasMessageError => MessageError is not null;

    /// <summary>灯箱里放大显示的图片;null = 没有打开。纯 UI 状态,换会话时关掉。</summary>
    [ObservableProperty] public partial ImageThumbViewModel? Lightbox { get; private set; }

    public bool HasLightbox => Lightbox is not null;

    partial void OnLightboxChanged(ImageThumbViewModel? value) => OnPropertyChanged(nameof(HasLightbox));

    [RelayCommand]
    private void OpenImage(ImageThumbViewModel image)
    {
        if (image.IsReady)
        {
            Lightbox = image;
        }
    }

    [RelayCommand]
    private void CloseLightbox() => Lightbox = null;

    /// <summary>计划文档全屏预览浮层(docs/design/03 §13.8,Octopus PlanPreviewModal):纯 UI 状态,换会话时关掉。</summary>
    [ObservableProperty] public partial string? PlanPreviewMarkdown { get; private set; }

    public bool HasPlanPreview => PlanPreviewMarkdown is not null;

    partial void OnPlanPreviewMarkdownChanged(string? value) => OnPropertyChanged(nameof(HasPlanPreview));

    [RelayCommand]
    private void OpenPlanPreview(string? markdown)
    {
        if (!string.IsNullOrWhiteSpace(markdown))
        {
            PlanPreviewMarkdown = markdown;
        }
    }

    [RelayCommand]
    private void ClosePlanPreview() => PlanPreviewMarkdown = null;

    /// <summary>当前活跃 Run 的持续秒数(设备断开时清零,规则 7)。</summary>
    [ObservableProperty] public partial int LiveElapsedSeconds { get; private set; }

    /// <summary>实时状态条的等宽耗时文案(例如 <c>0:12</c>),不足 1 秒或设备断开时为空。</summary>
    public string LiveElapsedText => LiveElapsedSeconds >= 1
        ? LiveElapsedSeconds >= 60
            ? $"{LiveElapsedSeconds / 60}:{LiveElapsedSeconds % 60:00}"
            : $"{LiveElapsedSeconds}s"
        : "";

    public bool HasLiveElapsed => LiveElapsedSeconds >= 1;

    /// <summary>实时状态条的轮换文案槽位(每 4 秒轮换一次,由界面按索引取本地化词条)。</summary>
    public int LivePhraseIndex => (LiveElapsedSeconds / 4) % 8;

    partial void OnLiveElapsedSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(LiveElapsedText));
        OnPropertyChanged(nameof(HasLiveElapsed));
        OnPropertyChanged(nameof(LivePhraseIndex));
    }

    /// <summary>从转录选区引用回复(docs/design/03 §13.8):加入输入框引用卡片并聚焦输入框。</summary>
    [RelayCommand]
    private void QuoteSelection(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            Composer.AddQuote(text);
        }
    }

    /// <summary>上下文占用 0–100;没有数据时为 0(<see cref="HasContext"/> 为假)。</summary>
    [ObservableProperty] public partial int ContextPercent { get; private set; }

    [ObservableProperty] public partial bool HasContext { get; private set; }

    /// <summary>最近一次上下文占用的明细(窗口、各部分的 tokens);输入框的上下文环点开的卡片据它画。没有数据时为 null。</summary>
    [ObservableProperty] public partial ContextUsageEventDto? Context { get; private set; }

    [ObservableProperty] public partial TodoPanelViewModel? Todo { get; private set; }

    [ObservableProperty] public partial GoalBarViewModel? Goal { get; private set; }

    /// <summary>有没有随时间变化的行(运行中的子代理要计时):视图据此决定要不要开每秒一次的定时器,定时器只调 <see cref="Tick"/>。</summary>
    [ObservableProperty] public partial bool NeedsTick { get; private set; }

    public bool IsEmpty => HasSession && !IsLoading && Rows.Count == 0;

    // ── 空会话的上下文(docs/design/03 §11.4):标题里的项目名、执行环境、分支、未提交改动数。都从 Store 读,不缓存事实 ──

    /// <summary>当前项目的名字(空会话标题「在 X 里做点什么?」)。</summary>
    [ObservableProperty] public partial string EmptyProjectName { get; private set; } = "";

    /// <summary>「设备 · 环境」:本机项目只有设备名,远程环境带上环境名(AGENTS.md §5:涉及执行的地方带上执行环境标识)。</summary>
    [ObservableProperty] public partial string EmptyEnvLabel { get; private set; } = "";

    [ObservableProperty] public partial bool EmptyEnvIsSsh { get; private set; }

    /// <summary>当前分支;git 概览未知(没取到 / 设备断开,规则 7)、不是仓库、分离头指针时为 null,不显示。</summary>
    [ObservableProperty] public partial string? EmptyBranch { get; private set; }

    [ObservableProperty] public partial bool HasEmptyBranch { get; private set; }

    /// <summary>未提交改动的文件数(Core 的 <see cref="GitStatusSummary"/> 唯一生成函数算出的总数);概览未知时为 0,不显示。</summary>
    [ObservableProperty] public partial int EmptyChanges { get; private set; }

    [ObservableProperty] public partial bool HasEmptyChanges { get; private set; }

    public bool HasNotices => Notices.Count > 0;

    public SessionRef? Session => _session;

    /// <summary>要求视图滚到并高亮某一行(收件箱点进来定位到交互卡片)。行已经在就立刻触发,还没到(快照在路上)就等它出现。</summary>
    public event Action<RowViewModel>? FocusRequested;

    /// <summary>
    /// 请求定位到一行(转录行的稳定 key,例如交互卡片是 <c>i:交互 id</c>);传 null 清掉待定的请求。
    /// 高亮是纯 UI 状态(<see cref="InteractionRowViewModel.IsHighlighted"/>),换会话时自动清掉。
    /// </summary>
    public void RequestFocus(string? rowKey)
    {
        _pendingFocus = rowKey;
        foreach (var row in Rows.OfType<InteractionRowViewModel>())
        {
            row.IsHighlighted = false;
        }

        TryFocus();
    }

    private void TryFocus()
    {
        if (_pendingFocus is not { } key || Rows.FirstOrDefault(r => r.Key == key) is not { } row)
        {
            return;
        }

        _pendingFocus = null;
        if (row is InteractionRowViewModel interaction)
        {
            interaction.IsHighlighted = true;
        }

        FocusRequested?.Invoke(row);
    }

    /// <summary>定时器每秒调一次:重新派生一遍(时间是输入指纹之外的唯一输入,所以强制),运行中子代理的耗时随时间前进。</summary>
    public void Tick()
    {
        _forceRebuild = true;
        Refresh();
    }

    /// <summary>当前项目在设备上的根目录(工具行把项目里的路径显示成相对的)。</summary>
    private string? ProjectRoot() =>
        _stores.Selection.State.Project is { } project && _stores.Workspace.State.Projects.TryGetValue(project, out var info) ? info.Path : null;

    private string DeviceName(string deviceId) =>
        _stores.Workspace.State.Devices.TryGetValue(deviceId, out var device) ? device.Name : deviceId;

    private void Refresh()
    {
        var selection = _stores.Selection.State;
        var workspace = _stores.Workspace.State;
        var conversations = _stores.Conversations.State;

        if (selection.Project is not { } project || selection.SessionId is not { } sessionId)
        {
            _session = null;
            HasSession = false;
            Title = "";
            HasMoreHistory = false;
            IsLoadingEarlier = false;
            _lastInputs = null;
            _lastRows = [];
            Reconcile([]);
            Todo = null;
            Goal = null;
            IsLoading = false;
            IsRunning = false;
            _runStartedAt = null;
            LiveElapsedSeconds = 0;
            PlanPreviewMarkdown = null;
            CanEditHistory = false;
            HasContext = false;
            ContextPercent = 0;
            Context = null;
            NeedsTick = false;
            Composer.SetHistory([]);
            Composer.UpdateContext(null);
            Composer.Update(null, null, null, null, SessionActivity.Idle, DeviceConnection.Connecting, null, []);
            OnPropertyChanged(nameof(IsEmpty));
            RefreshEmptyContext();
            return;
        }

        var session = new SessionRef(project.DeviceId, sessionId);
        if (_session != session)
        {
            Notices.Clear();
            OnPropertyChanged(nameof(HasNotices));
            _pendingFocus = null;
            Lightbox = null;
            PlanPreviewMarkdown = null;
            _runStartedAt = null;
            LiveElapsedSeconds = 0;
            IsLoadingEarlier = false;
            _watchedRuns.Clear();
        }

        _session = session;
        workspace.Devices.TryGetValue(project.DeviceId, out var device);
        var connection = device?.Connection ?? DeviceConnection.Connecting;
        var unknown = connection != DeviceConnection.Connected;
        var view = conversations.Sessions.GetValueOrDefault(session);
        var summary = workspace.Sessions.FirstOrDefault(s => s.Id == sessionId && s.Project == project);

        HasSession = true;
        Title = summary?.Title ?? view?.Meta.Title ?? "";
        IsLoading = view is null && !unknown;
        IsDeviceUnknown = unknown;
        var hasMore = view is { HasMore: true, Messages.Length: > 0 } && !unknown;
        if (HasMoreHistory != hasMore)
        {
            HasMoreHistory = hasMore;
            _forceRebuild = true;
        }

        var info = workspace.Projects.GetValueOrDefault(project);
        var fallback = info is null ? null : new EnvRefDto(project.DeviceId, info.EnvironmentName ?? "local", info.EnvironmentName ?? "local", info.Environment == EnvironmentKind.Ssh ? "ssh" : "local");
        // 只在这份转录的输入真的变了时重新派生 + 对齐:别的会话在流式、会话列表 / 设备 / 模型候选变了,都会走到这里,但和这份转录无关
        var activity = SessionActivityView.Of(sessionId, device?.Index, connection);
        var sessionRunning = activity == SessionActivity.Running;
        var inputs = TranscriptBuilder.Inputs.Of(conversations, session, fallback, unknown, sessionRunning);
        var rows = _lastRows;
        if (_forceRebuild || !inputs.SameAs(_lastInputs))
        {
            // Octopus 方案 A(docs/design/03 §13.8):按时间交错的块流——中间助手正文原地保留,连续思考与工具收成统一工作簇(不再套外层 WorkGroupRow)
            rows = TranscriptBuilder.Build(conversations, session, fallback, _clock.GetUtcNow(), unknown, groupFinishedWork: false, sessionRunning: sessionRunning, groupToolRuns: true);
            _lastInputs = inputs;
            _lastRows = rows;
            _lastUserText = rows.OfType<UserRow>().LastOrDefault()?.Text ?? _lastUserText;
            Composer.SetHistory([.. rows.OfType<UserRow>().Select(static u => u.Text).Where(static t => !string.IsNullOrWhiteSpace(t))]);
            Reconcile(rows);
        }

        _forceRebuild = false;
        TryFocus();

        IsRunning = sessionRunning;
        if (sessionRunning && !unknown)
        {
            _runStartedAt ??= _clock.GetUtcNow();
            LiveElapsedSeconds = (int)Math.Max(0, (_clock.GetUtcNow() - _runStartedAt.Value).TotalSeconds);
        }
        else
        {
            _runStartedAt = null;
            LiveElapsedSeconds = 0;
        }

        CanEditHistory = _messages is not null && !unknown && !IsRunning && device?.Role is not "viewer";
        MarkRegenerable();
        NeedsTick = !unknown && (IsRunning || rows.OfType<SubagentRow>().Any(r => r.View.IsActive));

        // 展开 / 收起是用户在这个会话里的选择:待办每更新一次、目标每评估一轮都会换一个新的视图模型,选择要带过去
        Todo = view?.Todo is { } todo && !(Todo?.View.Equals(todo) ?? false) ? new TodoPanelViewModel(todo) { IsExpanded = Todo?.IsExpanded ?? false } : view?.Todo is null ? null : Todo;
        EnsureSessionWorkflowsLoaded(session);
        var goal = conversations.GoalOf(session);
        Goal = goal is null ? null : new GoalBarViewModel(goal, unknown, ClearGoalCommand) { IsExpanded = Goal?.IsExpanded ?? false };

        var usage = LatestContextOf(conversations, session);
        HasContext = usage is { Window: > 0 };
        Context = HasContext ? usage : null;
        ContextPercent = PercentOf(usage);

        var activeRunId = ActiveRunOf(conversations, session, device?.Index, view?.ActiveRunId);
        EnsureActiveRunWatched(session, activeRunId, connection, conversations);

        var projectSettings = _stores.ProjectSettings.State.Of(project.DeviceId);
        Composer.UpdateContext(Context);
        Composer.Update(session, view?.Meta, view?.Queue, activeRunId, activity, connection, device?.Role,
            _stores.Providers.State.Of(project.DeviceId).Options,
            projectMaxContext: projectSettings.Known && projectSettings.Of(project.WorkspaceId)?.MaxContext == true);
        OnPropertyChanged(nameof(IsEmpty));
        RefreshEmptyContext();
    }

    /// <summary>
    /// 空会话的上下文胶囊。分支和改动数读 git 镜像(<see cref="ClientStores.Git"/>):只有「已知且可用」才显示,未知(设备断开 / 还没取到)时不拿旧值当现状(规则 7)。
    /// git 概览没有推送主题,平时由检查器的 Git 面板拉;空会话第一次出现、镜像里还没有这个项目时,这里经 <see cref="IGitCommands"/> 拉一次(每个会话最多一次)。
    /// </summary>
    private void RefreshEmptyContext()
    {
        if (_stores.Selection.State.Project is not { } project)
        {
            EmptyProjectName = "";
            EmptyEnvLabel = "";
            EmptyEnvIsSsh = false;
            SetEmptyGit(null, 0);
            return;
        }

        var workspace = _stores.Workspace.State;
        var info = workspace.Projects.GetValueOrDefault(project);
        var device = DeviceName(project.DeviceId);
        EmptyProjectName = info?.Name ?? "";
        EmptyEnvLabel = info?.EnvironmentName is { Length: > 0 } env ? $"{device} · {env}" : device;
        EmptyEnvIsSsh = info?.Environment == EnvironmentKind.Ssh;

        var git = _stores.Git.State.Of(project);
        var overview = git.Available ? git.Overview : null;
        SetEmptyGit(overview is { Detached: false, Branch.Length: > 0 } o ? o.Branch : null, overview is null ? 0 : git.Summary.Total);

        var connected = workspace.Devices.TryGetValue(project.DeviceId, out var d) && d.Connection == DeviceConnection.Connected;
        if (IsEmpty && _git is not null && connected && !git.Known && _session is { } session && _gitProbed != session)
        {
            _gitProbed = session;
            _ = _git.RefreshAsync(project); // 结果经 Store 回来(Git.Changed → 这里);失败就不显示分支,不打扰
        }
    }

    private void SetEmptyGit(string? branch, int changes)
    {
        EmptyBranch = branch;
        HasEmptyBranch = branch is not null;
        EmptyChanges = changes;
        HasEmptyChanges = changes > 0;
    }

    /// <summary>最近一次有效的上下文占用(检查器「上下文」页签与会话共用同一条派生)。</summary>
    public static ContextUsageEventDto? LatestContextOf(ConversationState conversations, SessionRef session) =>
        conversations.Runs.Values
            .Where(r => r.Ref.DeviceId == session.DeviceId && r.SessionId == session.SessionId && r.Context is { Window: > 0 })
            .OrderByDescending(r => r.Ref.RunId, StringComparer.Ordinal)
            .FirstOrDefault()?.Context;

    public static int PercentOf(ContextUsageEventDto? usage) =>
        usage is { Window: > 0 } ctx ? (int)Math.Clamp(Math.Round(100.0 * ctx.Used / ctx.Window), 0, 100) : 0;

    /// <summary>
    /// 「停止」和运行中切权限该打哪个 Run。
    /// 优先级:
    /// 1) 本地已镜像且仍在运行、且未落后于 <paramref name="index"/> 的 Run(例如 <c>runs.start</c> 刚返回、<c>activeRuns</c> 广播还在路上);
    /// 2) 权威 <c>activeRuns</c> 广播(<paramref name="index"/>)里属于本会话、且本地尚未收到明确终态的 Run——覆盖排队续跑、目标续跑、后台报告、定时任务、其他控制端发起的 Run,
    ///    避免按钮显示「停止」但 <c>_activeRunId</c> 为空或指向旧快照导致点击静默失效;
    /// 3) 会话快照里的 <paramref name="snapshotRunId"/> 兜底(已在 Store 里到达终态的不采用)。
    /// </summary>
    private static string? ActiveRunOf(ConversationState state, SessionRef session, ActiveRunIndex? index, string? snapshotRunId)
    {
        var live = state.Runs.Values
            .Where(r => r.Ref.DeviceId == session.DeviceId && r.SessionId == session.SessionId && r.Phase == RunPhase.Running
                && (index is null || r.StartedAtRev >= index.Rev || index.Runs.Any(a => a.RunId == r.Ref.RunId)))
            .Select(r => r.Ref.RunId)
            .OrderByDescending(id => id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (live is not null)
        {
            return live;
        }

        var indexed = index?.Runs
            .Where(r => r.SessionId == session.SessionId && !IsKnownTerminal(state, session.DeviceId, r.RunId))
            .Select(r => r.RunId)
            .OrderByDescending(id => id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (indexed is not null)
        {
            return indexed;
        }

        return snapshotRunId is null || IsKnownTerminal(state, session.DeviceId, snapshotRunId) ? null : snapshotRunId;
    }

    private static bool IsKnownTerminal(ConversationState state, string deviceId, string runId) =>
        state.Runs.TryGetValue(new RunRef(deviceId, runId), out var known) && RunLifecycle.IsTerminal(known.Phase);

    /// <summary>
    /// 当前正在查看的会话在设备上有未订阅的活动 Run(排队续跑、目标续跑、后台报告、定时任务、其他控制端或打开时已在跑):
    /// 主动经 <see cref="IConversationCommands.WatchRunAsync"/> 订阅其 <c>run/&lt;id&gt;</c> 主题,让流式输出、工具卡片和交互都能实时进入 Store。
    /// </summary>
    private void EnsureActiveRunWatched(SessionRef session, string? activeRunId, DeviceConnection connection, ConversationState conversations)
    {
        if (connection != DeviceConnection.Connected || activeRunId is not { Length: > 0 })
        {
            return;
        }

        var run = new RunRef(session.DeviceId, activeRunId);
        if (conversations.Runs.ContainsKey(run) || !_watchedRuns.TryAdd(run, 0))
        {
            return;
        }

        _ = WatchActiveRunAsync(run);
    }

    private async Task WatchActiveRunAsync(RunRef run)
    {
        if (!await _commands.WatchRunAsync(run).ConfigureAwait(false))
        {
            _watchedRuns.TryRemove(run, out _);
        }
    }

    // ───────────────────────── 行对齐 ─────────────────────────

    /// <summary>
    /// 把新派生的行对齐到 <see cref="Rows"/> 上:先删掉已经不在的行(从后往前),再按顺序原地更新 / 移动 / 插入。
    /// 先删是为了让「中间少了一行」只产生一次删除通知——否则它后面的每一行都会被逐个「移动」一格(n 次移动通知、每次 O(n) 查找,虚拟化列表每次都要重排)。
    /// </summary>
    private void Reconcile(ImmutableArray<TranscriptRow> all)
    {
        // 「这个会话里 Agent 写 / 改过文件」从完整的行算:成员收起后没有视图模型,但文件改动还在,检查器的「审查」页签不能跟着消失
        HasFileChanges = all.Any(static r => r is ToolRow { Kind: ToolKind.Edit or ToolKind.Write, Status: ToolRowStatus.Done });
        var rows = VisibleRows(all, out var depths);
        if (HasMoreHistory)
        {
            rows = [new LoadEarlierRow("history:earlier", IsLoadingEarlier), .. rows];
        }

        var wanted = new HashSet<string>(rows.Length, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            wanted.Add(row.Key);
        }

        // 同一个会话里「真的离开」的行带退场:审批 / 提问处理完,或者在用户确认删除的时间窗里消失的行
        var sameSession = _session is { } current && _rowsSession == current;
        var deleting = sameSession && _clock.GetUtcNow() <= _deleteExitUntil;
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(Rows[i].Key))
            {
                Rows[i].LeavesWithMotion = sameSession && (deleting || Rows[i] is InteractionRowViewModel);
                Rows.RemoveAt(i);
            }
        }

        _rowsSession = _session;

        var existing = new Dictionary<string, RowViewModel>(StringComparer.Ordinal);
        foreach (var row in Rows)
        {
            existing.TryAdd(row.Key, row);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var target = 0;
        foreach (var row in rows)
        {
            if (!seen.Add(row.Key))
            {
                continue;
            }

            var depth = depths.GetValueOrDefault(row.Key);
            if (target < Rows.Count && Rows[target].Key == row.Key)
            {
                Apply(Rows[target], row);
                Rows[target].GroupDepth = depth;
            }
            else if (existing.TryGetValue(row.Key, out var vm) && Rows.IndexOf(vm) is var old and >= 0 && old >= target)
            {
                Rows.Move(old, target);
                Apply(vm, row);
                vm.GroupDepth = depth;
            }
            else
            {
                var created = Create(row);
                created.GroupDepth = depth; // 插入之前标好:容器准备时读它来缩进
                Rows.Insert(target, created);
            }

            target++;
        }

        while (Rows.Count > target)
        {
            Rows[^1].LeavesWithMotion = false;
            Rows.RemoveAt(Rows.Count - 1);
        }

        PendingHere = Rows.Count(static r => r is InteractionRowViewModel);
    }

    /// <summary>
    /// 分组(「工作区」、连续工具分组)的展开状态(纯 UI 状态,按表头的 key 记;key 取自成员第一行,一串变长 / 一轮落库之后都稳定)。
    /// 收起的分组把紧跟在表头后面的 <see cref="GroupHeaderRow.Members"/> 行从转录里拿掉(不创建视图模型);展开的分组成员留着(里面还可能有收起的内层分组),
    /// <paramref name="depths"/> 记下每个可见成员在几层展开的分组里,用来缩进。
    /// </summary>
    private readonly HashSet<string> _expandedGroups = new(StringComparer.Ordinal);

    private ImmutableArray<TranscriptRow> VisibleRows(ImmutableArray<TranscriptRow> all, out Dictionary<string, int> depths)
    {
        depths = new(StringComparer.Ordinal);
        if (!all.Any(static r => r is GroupHeaderRow))
        {
            return all;
        }

        var visible = ImmutableArray.CreateBuilder<TranscriptRow>(all.Length);
        var ends = new Stack<int>(); // 每个展开着的外层分组的成员截止下标(不含)
        for (var i = 0; i < all.Length; i++)
        {
            while (ends.Count > 0 && i >= ends.Peek())
            {
                ends.Pop();
            }

            var row = all[i];
            visible.Add(row);
            if (ends.Count > 0)
            {
                depths[row.Key] = ends.Count;
            }

            if (row is not GroupHeaderRow group)
            {
                continue;
            }

            var count = Math.Min(group.Members, all.Length - i - 1);
            if (_expandedGroups.Contains(group.Key))
            {
                ends.Push(i + 1 + count);
            }
            else
            {
                i += count;
            }
        }

        return visible.ToImmutable();
    }

    private void OnGroupToggled(string key, bool expanded)
    {
        if (!(expanded ? _expandedGroups.Add(key) : _expandedGroups.Remove(key)))
        {
            return;
        }

        if (!_lastRows.IsDefault)
        {
            Reconcile(_lastRows);
            MarkRegenerable();
        }
    }

    /// <summary>这个会话里 Agent 写 / 改过文件(有已完成的写 / 改工具行):检查器据此自动给出「审查」页签(03 §11.5)。</summary>
    [ObservableProperty] public partial bool HasFileChanges { get; private set; }

    // ───────────────────────── 待处理条(docs/design/03 §11.3)─────────────────────────

    /// <summary>这个会话里正在等用户处理的卡片数(转录里的交互行)。</summary>
    [ObservableProperty] public partial int PendingHere { get; private set; }

    /// <summary>别的会话 / 设备上现在能处理的待办数(收件箱里扣掉这个会话的;外壳从收件箱算好填进来)。</summary>
    [ObservableProperty] public partial int PendingElsewhere { get; set; }

    /// <summary>输入框上方显示「N 项等你处理」条。</summary>
    public bool ShowsPendingBar => PendingHere > 0 || PendingElsewhere > 0;

    partial void OnPendingHereChanged(int value) => OnPropertyChanged(nameof(ShowsPendingBar));

    partial void OnPendingElsewhereChanged(int value) => OnPropertyChanged(nameof(ShowsPendingBar));

    private string? _lastPendingFocus;

    /// <summary>待处理条的「下一项」:在这个会话的交互卡片之间循环,滚过去并高亮。</summary>
    [RelayCommand]
    private void FocusNextPending()
    {
        var keys = Rows.OfType<InteractionRowViewModel>().Select(static r => r.Key).ToList();
        if (keys.Count == 0)
        {
            return;
        }

        var next = keys[(keys.IndexOf(_lastPendingFocus ?? "") + 1) % keys.Count];
        _lastPendingFocus = next;
        RequestFocus(next);
    }

    /// <summary>错误卡片 / 「没有模型」提示上的「打开模型与供应商设置」:交给外壳打开设置的那一段。</summary>
    public event Action? ProviderSettingsRequested;

    /// <summary>输入框页脚请求打开设置。</summary>
    public event Action? SettingsRequested;

    [RelayCommand]
    private void OpenProviderSettings() => ProviderSettingsRequested?.Invoke();

    /// <summary>输入框的 <c>/clear</c>:交给外壳在当前项目里开一个新会话(和 ⌘N 同一个意图)。</summary>
    public event Action? NewSessionRequested;

    /// <summary>待处理条的「其他会话」:交给外壳转到下一项(和 ⌘J 同一个意图)。</summary>
    public event Action? ElsewhereRequested;

    [RelayCommand]
    private void GoToElsewhere() => ElsewhereRequested?.Invoke();

    private static void Apply(RowViewModel vm, TranscriptRow row)
    {
        if (vm is InteractionRowViewModel interaction && row is InteractionRow ir)
        {
            interaction.Refresh(ir);
        }
        else
        {
            vm.Update(row);
        }
    }

    [RelayCommand]
    private async Task LoadEarlierAsync()
    {
        if (IsLoadingEarlier || _session is not { } session)
        {
            return;
        }

        if (!_stores.Conversations.State.Sessions.TryGetValue(session, out var view) || !view.HasMore || view.Messages.IsEmpty)
        {
            return;
        }

        var anchor = view.Messages[0].Id;
        IsLoadingEarlier = true;
        if (!_lastRows.IsDefault)
        {
            Reconcile(_lastRows);
        }

        try
        {
            await _commands.LoadEarlierAsync(session, anchor).ConfigureAwait(true);
        }
        finally
        {
            if (_session == session)
            {
                IsLoadingEarlier = false;
                if (!_lastRows.IsDefault)
                {
                    Reconcile(_lastRows);
                }
            }
        }
    }

    private RowViewModel Create(TranscriptRow row) => row switch
    {
        LoadEarlierRow r => new LoadEarlierRowViewModel(r, LoadEarlierCommand),
        UserRow r => new UserRowViewModel(r, ImagesOf(r)),
        AssistantRow r => new AssistantRowViewModel(r),
        ThinkingRow r => new ThinkingRowViewModel(r),
        ToolRow r => new ToolRowViewModel(r, DeviceName, ProjectRoot, OpenToolFile, _session?.DeviceId, _images, _mediaAttachments),
        WorkGroupRow r => new WorkGroupRowViewModel(r, _expandedGroups.Contains(r.Key), OnGroupToggled),
        ToolRunGroupRow r => new ToolRunGroupRowViewModel(r, _expandedGroups.Contains(r.Key), OnGroupToggled),
        WidgetRow r => new WidgetRowViewModel(r, () => _session ?? default, _widgets, DeviceName),
        WorkflowRow r => CreateWorkflowCard(r),
        SubagentRow r => new SubagentRowViewModel(r, StopSubagentCommand, OpenSubagentCommand),
        SubagentReportRow r => new ReportRowViewModel(r),
        CompactRow r => new CompactRowViewModel(r),
        ErrorRow r => new ErrorRowViewModel(r, RetryCommand, OpenProviderSettingsCommand),
        GoalStatusRow r => new GoalStatusRowViewModel(r),
        InteractionSummaryRow r => new InteractionSummaryRowViewModel(r),
        StatusRow r => new StatusRowViewModel(r),
        InteractionRow r => new InteractionRowViewModel(r, _session?.DeviceId ?? "", _commands, DeviceName, OnHandled, _clock, ExecutePlanInNewSessionAsync),
        _ => throw new InvalidOperationException($"Unknown transcript row {row.GetType().Name}"),
    };

    private void OpenToolFile(string relativePath)
    {
        if (FileTabs is { } tabs && _stores.Selection.State.Project is { } project)
        {
            _ = tabs.OpenAsync(project, relativePath);
        }
    }

    private async Task ExecutePlanInNewSessionAsync(PlanApprovalInteractionDto plan)
    {
        if (_stores.Selection.State.Project is not { } project)
        {
            return;
        }

        var created = await _commands.CreateSessionAsync(project, Composer.SelectedModel?.Alias).ConfigureAwait(true);
        if (created is not { } next)
        {
            return;
        }

        _stores.Selection.Update(_ => new SelectionState(project, next.SessionId));
        var options = Composer.Options() with { Mode = "code" };
        await _commands.ExecutePlanAsync(next, plan, $"Implement the approved plan from {plan.Path}.", options).ConfigureAwait(true);
    }

    private void EnsureSessionWorkflowsLoaded(SessionRef session)
    {
        if (_workflows is not null && _workflowsLoadedFor != session)
        {
            _workflowsLoadedFor = session;
            _ = LoadSessionWorkflowsAsync(session);
        }
    }

    private async Task LoadSessionWorkflowsAsync(SessionRef session)
    {
        if (_workflows is null)
        {
            return;
        }

        var list = await _workflows.ListSessionRunsAsync(session.DeviceId, session.SessionId).ConfigureAwait(false);
        if (!list.IsOk || list.Value is null || list.Value.Runs.Length == 0)
        {
            return;
        }

        // 订阅并拉取本会话最近一次工作流的权威快照
        await _workflows.WatchRunAsync(session.DeviceId, list.Value.Runs[0].RunId).ConfigureAwait(false);
    }

    private WorkflowRunCardViewModel CreateWorkflowCard(WorkflowRow row)
    {
        var deviceId = _session?.DeviceId ?? "";
        return new WorkflowRunCardViewModel(_stores, deviceId, row.RunId, _workflows, row.Key, row);
    }

    /// <summary>这条用户消息里的图片引用 → 缩略图(会话镜像里找消息;图片字节按需向设备取,不进 Store)。</summary>
    private IReadOnlyList<ImageThumbViewModel> ImagesOf(UserRow row)
    {
        if (_images is null || row.ImageCount == 0 || _session is not { } session
            || _stores.Conversations.State.Sessions.GetValueOrDefault(session) is not { } view
            || view.Messages.FirstOrDefault(m => m.Id == row.MessageId) is not { } message)
        {
            return [];
        }

        return [.. MessageImages.Of(message).Select(i => new ImageThumbViewModel(i.Mime, i.DataRef, ct => _images.LoadAsync(session.DeviceId, i.DataRef, ct)))];
    }

    private void OnHandled(HandledNotice notice)
    {
        if (Notices.All(n => n.InteractionId != notice.InteractionId))
        {
            Notices.Add(notice);
            OnPropertyChanged(nameof(HasNotices));
        }
    }

    // ───────────────────────── 意图 ─────────────────────────

    [RelayCommand]
    private void DismissNotice(HandledNotice notice)
    {
        Notices.Remove(notice);
        OnPropertyChanged(nameof(HasNotices));
    }

    /// <summary>失败的 Run:把最后一条用户消息再发一次(同一个发送入口,档位取输入框当前的)。</summary>
    [RelayCommand]
    private async Task RetryAsync()
    {
        if (_session is { } session && _lastUserText.Length > 0)
        {
            await _commands.SendAsync(session, _lastUserText, Composer.Options());
        }
    }

    [RelayCommand]
    private async Task StopSubagentAsync(SubagentRef card)
    {
        if (_subagents is not null && _stores.Conversations.State.Subagents.TryGetValue(card, out var entry))
        {
            await _subagents.StopAsync(entry);
        }
    }

    /// <summary>点开子代理的完整记录(右侧只读面板接入前:订阅它的子会话,内容在 Store 里)。</summary>
    [RelayCommand]
    private async Task OpenSubagentAsync(SubagentRef card)
    {
        if (_subagents is not null && _stores.Conversations.State.Subagents.TryGetValue(card, out var entry))
        {
            await _subagents.OpenAsync(entry);
        }
    }

    // ───────────────────────── 消息操作(编辑 / 分支 / 删除一轮) ─────────────────────────
    // 一个意图一个方法(规则 4):工具条、快捷键都调这里;改写由设备执行,结果经 history.reset 回到 Store。

    partial void OnMessageErrorChanged(string? value) => OnPropertyChanged(nameof(HasMessageError));

    [RelayCommand]
    private void DismissMessageError() => MessageError = null;

    [RelayCommand]
    private void BeginEdit(UserRowViewModel row)
    {
        if (!CanEditHistory)
        {
            return;
        }

        MessageError = null;
        row.IsConfirmingDelete = false;
        row.EditText = row.Text;
        row.IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit(UserRowViewModel row) => row.IsEditing = false;

    /// <summary>只改写这条提问的文字,后面的回复保留。</summary>
    [RelayCommand]
    private async Task SaveEditAsync(UserRowViewModel row)
    {
        if (_messages is null || _session is not { } session || string.IsNullOrWhiteSpace(row.EditText))
        {
            return;
        }

        MessageError = null;
        var result = await _messages.EditAsync(session, row.MessageId, row.EditText.Trim());
        if (result.IsOk)
        {
            row.IsEditing = false;
        }
        else
        {
            MessageError = MessageErrorKeys.Of(result);
        }
    }

    /// <summary>编辑后从这里重新运行:这条和之后的全部移除,再用新文字发一次。发送失败时历史已截断,文字放回输入框。</summary>
    [RelayCommand]
    private async Task ResendEditAsync(UserRowViewModel row)
    {
        if (_messages is null || _session is not { } session || string.IsNullOrWhiteSpace(row.EditText))
        {
            return;
        }

        MessageError = null;
        var text = row.EditText.Trim();
        var result = await _messages.EditAndResendAsync(session, row.MessageId, text, FilesOf(session, row.MessageId), Composer.Options());
        if (result.IsOk)
        {
            row.IsEditing = false;
            return;
        }

        if (result.ErrorKey == MessageActions.ResendFailedKey)
        {
            Composer.Draft = text; // 历史已经截断:别让用户丢掉这段文字
        }

        MessageError = MessageErrorKeys.Of(result);
    }

    /// <summary>
    /// 重新生成最近一轮的回复:用同一条提问(文字和附件都原样)重跑一次,旧回复被截断移除。和「编辑后重新运行」是同一个入口,只是文字不变。
    /// 只对最近一轮开放(更早的回复后面还有对话,重跑会把后面的全部截掉)。
    /// </summary>
    [RelayCommand]
    private async Task RegenerateAsync(AssistantRowViewModel row)
    {
        if (_messages is null || !CanEditHistory || !row.CanRegenerate || _session is not { } session
            || Rows.OfType<UserRowViewModel>().LastOrDefault() is not { } turn)
        {
            return;
        }

        MessageError = null;
        var result = await _messages.EditAndResendAsync(session, turn.MessageId, turn.Text, FilesOf(session, turn.MessageId), Composer.Options());
        if (result.IsOk)
        {
            return;
        }

        if (result.ErrorKey == MessageActions.ResendFailedKey)
        {
            Composer.Draft = turn.Text; // 历史已经截断:原提问放回输入框,用户可以直接再发
        }

        MessageError = MessageErrorKeys.Of(result);
    }

    /// <summary>原消息的附件(会话镜像里找;找不到就没有附件)。</summary>
    private IReadOnlyList<InputFile> FilesOf(SessionRef session, string messageId) =>
        _stores.Conversations.State.Sessions.GetValueOrDefault(session)?.Messages.FirstOrDefault(m => m.Id == messageId) is { } message
            ? MessageInputs.FilesOf(message)
            : [];

    /// <summary>每次对齐行之后标记助手回复的两个位置属性:「重新生成」落在哪一段(最后一条用户提问之后、最后一段已写完的助手文字),以及这段回复属不属于某一轮(能不能分支)。</summary>
    private void MarkRegenerable()
    {
        var lastUser = -1;
        var lastAssistant = -1;
        for (var i = 0; i < Rows.Count; i++)
        {
            if (Rows[i] is UserRowViewModel)
            {
                lastUser = i;
            }
            else if (Rows[i] is AssistantRowViewModel)
            {
                lastAssistant = i;
            }
        }

        var seenQuestion = false;
        for (var i = 0; i < Rows.Count; i++)
        {
            if (Rows[i] is UserRowViewModel)
            {
                seenQuestion = true;
            }
            else if (Rows[i] is AssistantRowViewModel assistant)
            {
                assistant.CanRegenerate = i == lastAssistant && lastUser >= 0 && i > lastUser && !assistant.IsStreaming && !IsRunning;
                assistant.HasTurn = seenQuestion; // 之前有可见提问 = 属于某一轮,可以分支
            }
        }
    }

    /// <summary>
    /// 从这段回复所在的这一轮分支出新会话并打开它(和用户消息上的「从这里分支」是同一个入口:<c>sessions.branch</c> 按「引出这一轮的提问」切,
    /// 所以带上的是到这一轮结束为止的全部,不会在一轮中间切断)。
    /// </summary>
    [RelayCommand]
    private async Task BranchReplyAsync(AssistantRowViewModel row)
    {
        if (_messages is null || !CanEditHistory || _session is not { } session || _stores.Selection.State.Project is not { } project
            || MessagesOf(session) is not { } messages || MessageTurns.QuestionOf(messages, row.MessageId) is not { } question)
        {
            return;
        }

        MessageError = null;
        var result = await _messages.BranchAsync(project, session.SessionId, question);
        if (!result.IsOk)
        {
            MessageError = MessageErrorKeys.Of(result);
        }
    }

    [RelayCommand]
    private void AskDeleteReply(AssistantRowViewModel row)
    {
        if (CanEditHistory)
        {
            row.IsConfirmingDelete = true;
        }
    }

    [RelayCommand]
    private void CancelDeleteReply(AssistantRowViewModel row) => row.IsConfirmingDelete = false;

    /// <summary>第二次确认之后删除这一轮 AI 的全部回复(提问留着)。范围取自会话镜像(<see cref="MessageTurns.ReplyOf"/>)。</summary>
    [RelayCommand]
    private async Task DeleteReplyAsync(AssistantRowViewModel row)
    {
        if (_messages is null || _session is not { } session)
        {
            return;
        }

        MessageError = null;
        var reply = MessagesOf(session) is { } messages ? MessageTurns.ReplyOf(messages, row.MessageId) : null;
        if (reply is not { } range)
        {
            row.IsConfirmingDelete = false;
            MessageError = MessageErrorKeys.Gone; // 这条回复已经不在会话里了(别的控制端先删了)
            return;
        }

        _deleteExitUntil = DateTimeOffset.MaxValue;
        var result = await _messages.DeleteReplyAsync(session, range.From, range.To);
        CloseDeleteExitWindow(result.IsOk);
        row.IsConfirmingDelete = false;
        if (!result.IsOk)
        {
            MessageError = MessageErrorKeys.Of(result);
        }
    }

    private IReadOnlyList<MessageDto>? MessagesOf(SessionRef session) =>
        _stores.Conversations.State.Sessions.GetValueOrDefault(session)?.Messages;

    /// <summary>从这一轮分支出新会话并打开它。</summary>
    [RelayCommand]
    private async Task BranchTurnAsync(UserRowViewModel row)
    {
        if (_messages is null || _session is not { } session || _stores.Selection.State.Project is not { } project)
        {
            return;
        }

        MessageError = null;
        var result = await _messages.BranchAsync(project, session.SessionId, row.MessageId);
        if (!result.IsOk)
        {
            MessageError = MessageErrorKeys.Of(result);
        }
    }

    [RelayCommand]
    private void AskDeleteTurn(UserRowViewModel row)
    {
        if (CanEditHistory)
        {
            row.IsEditing = false;
            row.IsConfirmingDelete = true;
        }
    }

    [RelayCommand]
    private void CancelDeleteTurn(UserRowViewModel row) => row.IsConfirmingDelete = false;

    /// <summary>第二次确认之后删除这一轮。</summary>
    [RelayCommand]
    private async Task DeleteTurnAsync(UserRowViewModel row)
    {
        if (_messages is null || _session is not { } session)
        {
            return;
        }

        MessageError = null;
        _deleteExitUntil = DateTimeOffset.MaxValue;
        var result = await _messages.DeleteTurnAsync(session, row.MessageId);
        CloseDeleteExitWindow(result.IsOk);
        row.IsConfirmingDelete = false;
        if (!result.IsOk)
        {
            MessageError = MessageErrorKeys.Of(result);
        }
    }

    /// <summary>删除请求结束:成功的话再留一小段时间(删除事件可能比结果晚到),失败就立即关上。</summary>
    private void CloseDeleteExitWindow(bool ok) =>
        _deleteExitUntil = ok ? _clock.GetUtcNow() + DeleteExitWindow : DateTimeOffset.MinValue;

    [RelayCommand]
    private async Task ClearGoalAsync()
    {
        if (_goals is not null && _session is { } session)
        {
            await _goals.ClearAsync(session);
        }
    }
}
