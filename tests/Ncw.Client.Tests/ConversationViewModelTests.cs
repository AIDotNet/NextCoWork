using System.Collections.Immutable;
using Ncw.Client.Actions;
using Ncw.Client.Mock;
using Ncw.Client.Services;
using Ncw.Client.Stores;
using Ncw.Client.Transcript;
using Ncw.Client.ViewModels;
using Ncw.Core.Domain;
using Ncw.Protocol.Methods;

namespace Ncw.Client.Tests;

/// <summary>会话列表过滤 / 排序、输入框状态机(发送 / 运行中 / 排队 / 中止)、转录行的稳定性、交互卡片的回答与冲突提示。</summary>
public class ConversationViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 10, 0, 0, TimeSpan.Zero);
    private static readonly ProjectRef Project = new("local", "nextcowork");
    private static readonly SessionRef Session = new("local", "s-ncw-1");

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>记录调用的假命令:单测里不起设备连接。</summary>
    private sealed class FakeCommands : IConversationCommands
    {
        public List<string> Calls { get; } = [];
        public List<string> WatchedRuns { get; } = [];
        public SendOptionsDto? LastOptions { get; private set; }
        public InteractionResponseDto? LastResponse { get; private set; }
        public SendResult SendResult { get; set; } = new(SendOutcome.Started);
        public bool QueueAccepted { get; set; } = true;
        public InteractionResult RespondResult { get; set; } = new(InteractionOutcome.Answered);
        public List<string> ExecutedPlans { get; } = [];

        public Task<SendResult> SendAsync(SessionRef session, string text, SendOptionsDto options, CancellationToken ct = default)
        {
            Calls.Add($"send:{text}");
            LastOptions = options;
            return Task.FromResult(SendResult);
        }

        public Task<bool> EnqueueAsync(SessionRef session, string text, SendOptionsDto options, CancellationToken ct = default)
        {
            Calls.Add($"enqueue:{text}");
            LastOptions = options;
            return Task.FromResult(QueueAccepted);
        }

        public Task<bool> SteerAsync(SessionRef session, string text, SendOptionsDto options, CancellationToken ct = default)
        {
            Calls.Add($"steer:{text}");
            return Task.FromResult(QueueAccepted);
        }

        public Task<bool> AbortAsync(RunRef run, CancellationToken ct = default)
        {
            Calls.Add($"abort:{run.RunId}");
            return Task.FromResult(true);
        }

        public Task<bool> WatchRunAsync(RunRef run, CancellationToken ct = default)
        {
            WatchedRuns.Add(run.RunId);
            return Task.FromResult(true);
        }

        public Task<bool> PromoteQueuedAsync(SessionRef session, string itemId, CancellationToken ct = default)
        {
            Calls.Add($"promote:{itemId}");
            return Task.FromResult(true);
        }

        public Task<bool> RemoveQueuedAsync(SessionRef session, string itemId, CancellationToken ct = default)
        {
            Calls.Add($"remove:{itemId}");
            return Task.FromResult(true);
        }

        public Task<InteractionResult> RespondAsync(string deviceId, InteractionDto interaction, InteractionResponseDto response, CancellationToken ct = default)
        {
            Calls.Add($"respond:{interaction.Id}");
            LastResponse = response;
            return Task.FromResult(RespondResult);
        }

        public Task<SessionRef?> CreateSessionAsync(ProjectRef project, string? model = null, CancellationToken ct = default) =>
            Task.FromResult<SessionRef?>(new SessionRef(project.DeviceId, "s-plan-exec"));

        public Func<SessionRef, string, int, Task<bool>>? OnLoadEarlier { get; set; }

        public Task<bool> LoadEarlierAsync(SessionRef session, string beforeMessageId, int limit = 50, CancellationToken ct = default)
        {
            Calls.Add($"loadEarlier:{beforeMessageId}:{limit}");
            return OnLoadEarlier is not null ? OnLoadEarlier(session, beforeMessageId, limit) : Task.FromResult(true);
        }

        public Task<SendResult> ExecutePlanAsync(SessionRef session, PlanApprovalInteractionDto approval, string text, SendOptionsDto options, CancellationToken ct = default)
        {
            ExecutedPlans.Add($"{session.DeviceId}:{session.SessionId}:{approval.PlanId}:{options.Mode}");
            return Task.FromResult(new SendResult(SendOutcome.Started));
        }
    }

    private sealed class FakeFileTabs : IFileTabHost
    {
        public List<(ProjectRef Project, string Path, int? Line)> Opened { get; } = [];

        public Task OpenAsync(ProjectRef project, string path, int? line = null)
        {
            Opened.Add((project, path, line));
            return Task.CompletedTask;
        }

        public void CloseInside(ProjectRef project, string path) { }
    }

    private static ModelOptionDto[] Options() =>
    [
        new("anthropic", "Anthropic", "opus", "Opus", "opus", 200_000, 32_000, true, true, true, true, "effort", ["low", "high"], "anthropic"),
        new("anthropic", "Anthropic", "haiku", "Haiku", "haiku", 200_000, 16_000, true, true, false, true, null, null, "anthropic"),
    ];

    private static ClientStores Stores(string role = "owner", bool running = false)
    {
        var stores = MockWorkspace.Create(Now);
        stores.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with
            {
                Role = role,
                Index = running ? new ActiveRunIndex("local", [new ActiveRun("local", "run-1", "s-ncw-1", "nextcowork", 0)]) { Rev = 1 } : new ActiveRunIndex("local", []) { Rev = 1 },
            }),
        });
        stores.Providers.Update(_ => new ProvidersMirror(ImmutableDictionary<string, DeviceProviders>.Empty.Add("local",
            DeviceProviders.Unknown with { Known = true, Options = [.. Options()] })));
        stores.Selection.Update(_ => new SelectionState(Project, "s-ncw-1"));
        var meta = new SessionDto("s-ncw-1", "nextcowork", null, "user", "t", null, "opus", null, "code", "auto", false, false, 1, 2);
        stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local",
            new SessionTopicState(new SessionPageDto(meta, [], false, [], [], []), new QueueDto("s-ncw-1", 1, []), running ? "run-1" : null)));
        return stores;
    }

    private static ConversationViewModel Conversation(ClientStores stores, FakeCommands commands) => new(stores, commands, clock: new Clock());

    private static ProjectSettingsDto ProjectSettings(bool maxContext) =>
        new("nextcowork", "ask", ModelPickDto.None, "code", "auto", true, maxContext, null, null);

    private static void SetProjectSettings(ClientStores stores, bool maxContext, long rev = 1) =>
        stores.ProjectSettings.Update(m => ServicesReducer.ApplyProjectSettings(m, "local", new ProjectSettingsTopicState(rev, [ProjectSettings(maxContext)])));

    /// <summary>把「工作区」和连续工具分组一层层全部展开(展开外层之后才看得见内层表头),以便检查各工具行。</summary>
    private static void ExpandAllGroups(ConversationViewModel convo)
    {
        while (convo.Rows.OfType<IGroupHeaderRowViewModel>().FirstOrDefault(g => !g.IsExpanded) is { } group)
        {
            group.IsExpanded = true;
        }
    }

    // ───────────────────────── 会话列表 ─────────────────────────

    private static SessionSummary S(string id, string title, int minutesAgo, bool archived = false, bool favorited = false) =>
        new(id, Project, title, Now.AddMinutes(-minutesAgo), archived, favorited);

    [Fact]
    public void Session_list_puts_favorites_first_then_newest_and_hides_archived_until_asked()
    {
        var sessions = new[] { S("a", "old", 60), S("b", "new", 1), S("c", "fav", 600, favorited: true), S("d", "gone", 2, archived: true) };

        Assert.Equal(["c", "b", "a"], SessionListQuery.Apply(sessions, null, showArchived: false).Select(s => s.Id));
        Assert.Equal(["c", "b", "a", "d"], SessionListQuery.Apply(sessions, "", showArchived: true).Select(s => s.Id)); // 归档的排最后
    }

    [Fact]
    public void Session_list_search_is_case_insensitive_and_ties_are_stable()
    {
        var sessions = new[] { S("2", "Fix CI", 5), S("1", "fix login", 5), S("3", "docs", 1) };

        Assert.Equal(["1", "2"], SessionListQuery.Apply(sessions, "  FIX ", false).Select(s => s.Id));
    }

    [Fact]
    public void Session_activity_comes_from_the_authoritative_index_and_is_unknown_when_the_device_drops()
    {
        var index = new ActiveRunIndex("local", [new ActiveRun("local", "r", "s1", "w", 0)]);

        Assert.Equal(SessionActivity.Running, SessionActivityView.Of("s1", index, DeviceConnection.Connected));
        Assert.Equal(SessionActivity.Idle, SessionActivityView.Of("s2", index, DeviceConnection.Connected));
        Assert.Equal(SessionActivity.Unknown, SessionActivityView.Of("s1", index, DeviceConnection.Connecting));
        Assert.Equal(SessionActivity.Idle, SessionActivityView.Of("s2", index, DeviceConnection.Offline));
    }

    [Fact]
    public void Project_panel_shows_running_from_active_runs_and_unknown_after_disconnect()
    {
        var stores = Stores(running: true);
        var panel = new ProjectPanelViewModel(stores, new LayoutActions(stores));

        Assert.True(panel.Sessions.Single(s => s.Id == "s-ncw-1").IsRunning);

        stores.Workspace.Update(w => w with { Devices = w.Devices.SetItem("local", w.Devices["local"] with { Connection = DeviceConnection.Connecting }) });
        var item = panel.Sessions.Single(s => s.Id == "s-ncw-1");
        Assert.False(item.IsRunning);
        Assert.True(item.IsUnknown); // 既不判成结束,也不继续算运行中
        Assert.True(panel.IsDeviceUnknown);
    }

    [Fact]
    public void Session_list_reducer_replaces_one_project_ignores_older_meta_and_removes()
    {
        var state = WorkspaceState.Empty with { Sessions = [S("keep", "other project", 1) with { Project = new ProjectRef("local", "other") }] };
        state = SessionListReducer.ApplyList(state, Project, [new SessionListItemDto("a", "A", Now.ToUnixTimeMilliseconds(), false, true, false)]);

        Assert.Equal(["keep", "a"], state.Sessions.Select(s => s.Id));
        Assert.True(state.Sessions.Single(s => s.Id == "a").Favorited);

        var older = new SessionDto("a", "nextcowork", null, "user", "renamed", null, "m", null, "code", "auto", true, false, 1, Now.AddHours(-1).ToUnixTimeMilliseconds());
        Assert.Same(state, SessionListReducer.ApplyMeta(state, "local", older)); // 更旧的元数据不倒退
        var newer = older with { UpdatedAt = Now.AddHours(1).ToUnixTimeMilliseconds() };
        Assert.Equal("renamed", SessionListReducer.ApplyMeta(state, "local", newer).Sessions.Single(s => s.Id == "a").Title);
        Assert.DoesNotContain(SessionListReducer.Remove(state, "local", "a").Sessions, s => s.Id == "a");
    }

    [Fact]
    public async Task Create_session_jumps_to_existing_empty_session_instead_of_creating_unlimited_empty_sessions()
    {
        var stores = MockWorkspace.Create(Now);
        var emptyOld = new SessionSummary("s-empty-old", Project, "新对话", Now.AddMinutes(-10), IsEmpty: true);
        var emptyNew = new SessionSummary("s-empty-new", Project, "新对话", Now.AddMinutes(-1), IsEmpty: true);
        stores.Workspace.Update(w => w with { Sessions = w.Sessions.Add(emptyOld).Add(emptyNew) });

        var devices = new Ncw.Client.Devices.DeviceRegistry();
        var conversations = new ConversationActions(devices);
        var actions = new SessionActions(stores, devices, conversations);

        // 即使设备未连接，也直接跳转到已有的空白新会话，而不是新建
        var result = await actions.CreateAsync(Project);
        Assert.True(result.IsOk);
        Assert.Equal("s-empty-new", result.Value);
        Assert.Equal(new SelectionState(Project, "s-empty-new"), stores.Selection.State);

        // 已有消息的空标记会话不会被误复用
        stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local",
            new SessionTopicState(
                new SessionPageDto(new SessionDto("s-empty-new", "nextcowork", null, "chat", "新对话", "default", "sonnet", null, "code", "auto", false, false, 1, 2),
                    [new MessageDto("u1", "user", 1, false, "[]")], false, [], [], []),
                new QueueDto("s-empty-new", 0, []), null)));

        var fallback = await actions.CreateAsync(Project);
        Assert.True(fallback.IsOk);
        Assert.Equal("s-empty-old", fallback.Value);
        Assert.Equal(new SelectionState(Project, "s-empty-old"), stores.Selection.State);
    }

    // ───────────────────────── 输入框状态机 ─────────────────────────

    [Theory]
    [InlineData("hello", SessionActivity.Idle, DeviceConnection.Connected, "owner", ComposerPrimary.Send)]
    [InlineData("", SessionActivity.Idle, DeviceConnection.Connected, "owner", ComposerPrimary.Disabled)]
    [InlineData("  ", SessionActivity.Idle, DeviceConnection.Connected, "owner", ComposerPrimary.Disabled)]
    [InlineData("", SessionActivity.Running, DeviceConnection.Connected, "member", ComposerPrimary.Stop)]
    [InlineData("more", SessionActivity.Running, DeviceConnection.Connected, "member", ComposerPrimary.Queue)]
    [InlineData("hello", SessionActivity.Unknown, DeviceConnection.Connecting, "owner", ComposerPrimary.Disabled)]
    [InlineData("hello", SessionActivity.Idle, DeviceConnection.Offline, "owner", ComposerPrimary.Disabled)]
    [InlineData("hello", SessionActivity.Idle, DeviceConnection.Connected, "viewer", ComposerPrimary.Disabled)]
    public void Composer_primary_action_follows_draft_activity_connection_and_role(string draft, SessionActivity activity, DeviceConnection connection, string role, ComposerPrimary expected)
    {
        Assert.Equal(expected, ComposerLogic.Of(draft, true, activity, connection, role, hasModel: true).Primary);
    }

    [Fact]
    public void Composer_running_with_text_can_queue_steer_and_stop_but_not_send()
    {
        var state = ComposerLogic.Of("next", true, SessionActivity.Running, DeviceConnection.Connected, "member", true);

        Assert.Equal((false, true, true, true), (state.CanSend, state.CanQueue, state.CanSteer, state.CanStop));
        Assert.False(ComposerLogic.Of("x", true, SessionActivity.Idle, DeviceConnection.Connected, "member", hasModel: false).CanSend);
        Assert.Equal(ComposerBlock.NoModel, ComposerLogic.Of("x", true, SessionActivity.Idle, DeviceConnection.Connected, "member", false).Block);
        Assert.Equal(ComposerBlock.NoSession, ComposerLogic.Of("x", false, SessionActivity.Idle, DeviceConnection.Connected, "owner", true).Block);
    }

    [Fact]
    public void Full_access_is_owner_only_and_thinking_levels_follow_the_model()
    {
        Assert.Equal(["ask", "auto", "full"], ComposerLogic.PermissionModesFor("owner"));
        Assert.Equal(["ask", "auto"], ComposerLogic.PermissionModesFor("member"));
        Assert.Equal("ask", ComposerLogic.ClampPermission("full", "member"));

        Assert.Equal(["auto", "low", "high"], ComposerLogic.ThinkingLevels(Options()[0]));
        Assert.False(ComposerLogic.CanDisableThinking(Options()[0]));
        var toggleOrEffortWithNone = Options()[0] with { ReasoningEfforts = ["none", "low", "high"] };
        Assert.True(ComposerLogic.CanDisableThinking(toggleOrEffortWithNone));
        Assert.Equal(["auto", "off", "low", "high"], ComposerLogic.ThinkingLevels(toggleOrEffortWithNone));
        Assert.Equal(["auto"], ComposerLogic.ThinkingLevels(Options()[0] with { ThinkingMode = "always", ReasoningEfforts = null }));
        Assert.Equal(["off"], ComposerLogic.ThinkingLevels(Options()[1]));
        Assert.Equal("off", ComposerLogic.ClampThinking("high", Options()[1]));
        Assert.Equal("auto", ComposerLogic.ClampThinking("off", Options()[0]));
    }

    [Fact]
    public void Switching_to_a_model_that_cannot_disable_thinking_automatically_selects_thinking()
    {
        var commands = new FakeCommands();
        var stores = Stores();
        var convo = Conversation(stores, commands);
        var composer = convo.Composer;

        // 切到不支持思考的模型 haiku 时，当前档位被夹到 off；再切回不支持关闭思考的 opus 时，自动回到 auto
        var haiku = composer.Models.Single(m => m.Alias == "haiku");
        var opus = composer.Models.Single(m => m.Alias == "opus");
        composer.PickModelCommand.Execute(haiku);
        Assert.Equal("off", composer.Thinking);
        Assert.Equal(["off"], composer.ThinkingChoices);

        composer.PickModelCommand.Execute(opus);
        Assert.Equal("auto", composer.Thinking);
        Assert.Equal(["auto", "low", "high"], composer.ThinkingChoices);
    }

    [Fact]
    public async Task Sending_passes_the_chosen_options_clears_the_draft_and_keeps_it_when_the_device_refuses()
    {
        var commands = new FakeCommands();
        var convo = Conversation(Stores(), commands);
        var composer = convo.Composer;
        composer.SetPermissionCommand.Execute("auto");
        composer.SetThinkingCommand.Execute("high");
        composer.Draft = "  go  ";

        await composer.SendCommand.ExecuteAsync(null);

        Assert.Equal(["send:go"], commands.Calls);
        Assert.Equal(("opus", "high", "auto"), (commands.LastOptions!.Model, commands.LastOptions.Thinking, commands.LastOptions.PermissionMode));
        Assert.Equal("", composer.Draft);

        commands.SendResult = new SendResult(SendOutcome.Unavailable);
        composer.Draft = "keep me";
        await composer.SendCommand.ExecuteAsync(null);
        Assert.Equal("keep me", composer.Draft); // 失败不丢用户写的字
        Assert.Equal(SendOutcome.Unavailable, composer.LastFailure);
    }

    [Fact]
    public async Task Project_max_context_mirror_reaches_the_composer_and_updates_without_reopening_the_conversation()
    {
        var commands = new FakeCommands();
        var stores = Stores();
        SetProjectSettings(stores, maxContext: true);
        var convo = Conversation(stores, commands);
        convo.Composer.Draft = "go";

        await convo.Composer.SendCommand.ExecuteAsync(null);

        Assert.True(commands.LastOptions!.MaxContext);

        SetProjectSettings(stores, maxContext: false, rev: 2);
        Assert.False(convo.Composer.Options().MaxContext);
    }

    [Fact]
    public async Task While_running_text_is_queued_or_steered_and_empty_submit_stops_the_run()
    {
        var commands = new FakeCommands();
        var convo = Conversation(Stores(running: true), commands);
        var composer = convo.Composer;

        Assert.Equal(ComposerPrimary.Stop, composer.State.Primary);
        await composer.SubmitCommand.ExecuteAsync(null);
        Assert.Equal(["abort:run-1"], commands.Calls);

        composer.Draft = "also fix the readme";
        Assert.Equal(ComposerPrimary.Queue, composer.State.Primary);
        await composer.SendCommand.ExecuteAsync(null); // 运行中不能「发送」:不会开第二个 Run
        await composer.SubmitCommand.ExecuteAsync(null);
        composer.Draft = "right now";
        await composer.SteerCommand.ExecuteAsync(null);

        Assert.Equal(["abort:run-1", "enqueue:also fix the readme", "steer:right now"], commands.Calls);
    }

    [Fact]
    public async Task Stop_targets_the_live_run_not_the_one_in_the_stale_session_snapshot()
    {
        // 快照拿到的时候 run-1 在跑;之后 run-1 收口、会话又自己起了 run-2(排队续跑 / 目标续跑)。停止必须打在 run-2 上:
        // 打在已结束的 run-1 上,设备静默成功,界面不报错,run-2 照常跑——「取消了但 Agent 没停」。
        var commands = new FakeCommands();
        var stores = Stores(running: true);
        var run1 = new RunRef("local", "run-1");
        var run2 = new RunRef("local", "run-2");
        stores.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run1, "s-ncw-1", 1));
        stores.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run2, "s-ncw-1", 2));
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run1, c.Runs[run1] with { Phase = RunPhase.Done, Settled = true }) });
        var convo = Conversation(stores, commands);

        await convo.Composer.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(["abort:run-2"], commands.Calls);
    }

    [Fact]
    public async Task Stop_targets_the_authoritative_active_run_from_device_index_even_when_unwatched()
    {
        // 排队续跑 / 目标续跑 / 后台子代理汇报 / 其他控制端起了 run-2:device.Index(activeRuns 权威广播)已经切到 run-2,
        // 但 Conversations.Runs 里只有已结束的 run-1、会话快照里的 ActiveRunId 仍是 run-1。
        // 按钮显示停止,点击必须打在 run-2 上(而不是 _activeRunId == null 静默无反应),并主动订阅 run-2 的事件流。
        var commands = new FakeCommands();
        var stores = Stores(running: true);
        var run1 = new RunRef("local", "run-1");
        stores.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run1, "s-ncw-1", 1));
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run1, c.Runs[run1] with { Phase = RunPhase.Done, Settled = true }) });
        stores.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with
            {
                Index = new ActiveRunIndex("local", [new ActiveRun("local", "run-2", "s-ncw-1", "nextcowork", 0)]) { Rev = 2 },
            }),
        });

        var convo = Conversation(stores, commands);

        Assert.True(convo.Composer.PrimaryIsStop);
        Assert.Equal(["run-2"], commands.WatchedRuns);

        await convo.Composer.StopCommand.ExecuteAsync(null);

        Assert.Equal(["abort:run-2"], commands.Calls);
    }

    [Fact]
    public async Task Stop_prefers_newer_device_index_run_over_stale_snapshot_and_unreconciled_mirror()
    {
        // 场景 A:打开会话时快照里有 run-1(未进 Conversations.Runs),随后 run-1 结束并排队续跑起 run-2(device.Index 切到 run-2)
        var commandsA = new FakeCommands();
        var storesA = Stores(running: true);
        storesA.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with
            {
                Index = new ActiveRunIndex("local", [new ActiveRun("local", "run-2", "s-ncw-1", "nextcowork", 0)]) { Rev = 2 },
            }),
        });
        var convoA = Conversation(storesA, commandsA);
        await convoA.Composer.StopCommand.ExecuteAsync(null);
        Assert.Equal(["abort:run-2"], commandsA.Calls);

        // 场景 B:Conversations.Runs 里还留着未对账的旧 run-1(StartedAtRev = 1),但 device.Index(Rev = 2)已经切到 run-2
        var commandsB = new FakeCommands();
        var storesB = Stores(running: true);
        var run1 = new RunRef("local", "run-1");
        storesB.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run1, "s-ncw-1", 1));
        storesB.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with
            {
                Index = new ActiveRunIndex("local", [new ActiveRun("local", "run-2", "s-ncw-1", "nextcowork", 0)]) { Rev = 2 },
            }),
        });
        var convoB = Conversation(storesB, commandsB);
        await convoB.Composer.StopCommand.ExecuteAsync(null);
        Assert.Equal(["abort:run-2"], commandsB.Calls);
    }

    [Fact]
    public async Task Queued_items_can_be_promoted_and_removed()
    {
        var commands = new FakeCommands();
        var stores = Stores(running: true);
        var convo = Conversation(stores, commands);
        stores.Conversations.Update(c => ConversationReducer.ApplyQueue(c, "local",
            new QueueDto("s-ncw-1", 5, [new QueueItemDto("q1", [new InputPartDto(InputPartKinds.Text, "later")], QueueStates.Pending, 0, 1, null, new SendOptionsDto("opus"))])));

        var item = Assert.Single(convo.Composer.Queue);
        Assert.Equal("later", item.Text);
        await convo.Composer.PromoteCommand.ExecuteAsync(item);
        await convo.Composer.RemoveQueuedCommand.ExecuteAsync(item);
        Assert.Equal(["promote:q1", "remove:q1"], commands.Calls);
    }

    [Fact]
    public void Composer_is_blocked_while_the_device_is_unknown_and_the_model_picker_lists_candidates()
    {
        var stores = Stores(running: true);
        var convo = Conversation(stores, new FakeCommands());
        Assert.Equal(["Opus", "Haiku"], convo.Composer.Models.Select(m => m.DisplayName));
        Assert.Equal("200K", convo.Composer.Models[0].WindowText);

        stores.Workspace.Update(w => w with { Devices = w.Devices.SetItem("local", w.Devices["local"] with { Connection = DeviceConnection.Connecting, Role = null }) });

        Assert.True(convo.IsDeviceUnknown);
        Assert.Equal(ComposerBlock.DeviceUnavailable, convo.Composer.State.Block);
        Assert.False(convo.Composer.State.CanStop); // 状态未知:既不能发送也不能停止
        Assert.False(convo.NeedsTick);
    }

    // ───────────────────────── 转录 ─────────────────────────

    private static MessageDto Assistant(string id, params string[] parts) => new(id, "assistant", 1, false, "[" + string.Join(",", parts) + "]");

    [Fact]
    public void Rows_keep_their_identity_and_ui_state_when_the_store_updates()
    {
        var stores = Stores(running: true);
        var convo = Conversation(stores, new FakeCommands());
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run, RunView.New(run, "s-ncw-1", 1) with { Phase = RunPhase.Running, Thinking = ImmutableDictionary<string, string>.Empty.Add("m1", "hmm"), Streaming = ImmutableDictionary<string, string>.Empty.Add("m1", "Hel") }) });

        var thinking = Assert.IsType<ThinkingRowViewModel>(convo.Rows[0]);
        thinking.IsExpanded = true;
        var text = Assert.IsType<AssistantRowViewModel>(convo.Rows[1]);
        Assert.Equal("Hel", text.Text);

        // 更多增量:同一个行对象原地更新
        stores.Conversations.Update(c => ConversationReducer.ApplyRunEvent(c, "local", "run-1", 1, new MessageDeltaEventDto("m1", 0, "text", "lo")));
        Assert.Same(text, convo.Rows[1]);
        Assert.Equal("Hello", text.Text);
        Assert.True(thinking.IsExpanded);

        // 落库:流式的行和落库后的行是同一个 key(同一个对象),不闪
        stores.Conversations.Update(c => ConversationReducer.ApplyRunEvent(c, "local", "run-1", 2,
            new MessageEndEventDto(Assistant("m1", "{\"type\":\"thinking\",\"text\":\"hmm\",\"durationMs\":2000}", "{\"type\":\"text\",\"text\":\"Hello world\"}"))));
        Assert.Same(thinking, convo.Rows[0]);
        Assert.Same(text, convo.Rows[1]);
        Assert.Equal("Hello world", text.Text);
        Assert.False(text.IsStreaming);
        Assert.Equal(2, thinking.Seconds);
    }

    [Fact]
    public void The_transcript_is_only_rederived_when_its_own_inputs_change()
    {
        var stores = Stores(running: true);
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run, RunView.New(run, "s-ncw-1", 1) with { Phase = RunPhase.Running }) });
        var state = stores.Conversations.State;
        var before = TranscriptBuilder.Inputs.Of(state, Session, null, false);

        // 另一个会话的 Run 在流式:和这份转录无关
        var other = new RunRef("local", "run-other");
        var unrelated = state with { Runs = state.Runs.SetItem(other, RunView.New(other, "s-other", 1) with { Phase = RunPhase.Running }) };
        Assert.True(TranscriptBuilder.Inputs.Of(unrelated, Session, null, false).SameAs(before));

        // 自己的 Run 来了增量:要重新派生
        var own = ConversationReducer.ApplyRunEvent(state, "local", "run-1", 1, new MessageDeltaEventDto("m1", 0, "text", "hi"));
        Assert.False(TranscriptBuilder.Inputs.Of(own, Session, null, false).SameAs(before));
        Assert.False(TranscriptBuilder.Inputs.Of(state, Session, null, true).SameAs(before)); // 断线
    }

    [Fact]
    public void Removing_a_row_in_the_middle_is_one_removal_not_a_cascade_of_moves()
    {
        var stores = Stores();
        var convo = Conversation(stores, new FakeCommands());
        MessageDto User(string id, string text) => new(id, "user", 1, false, $"[{{\"type\":\"text\",\"text\":\"{text}\"}}]");
        var messages = Enumerable.Range(0, 20).SelectMany(i => new[] { User($"u{i}", $"q{i}"), Assistant($"a{i}", $"{{\"type\":\"text\",\"text\":\"a{i}\"}}") }).ToList();
        void Load(IEnumerable<MessageDto> list)
        {
            var meta = new SessionDto("s-ncw-1", "nextcowork", null, "user", "t", null, "opus", null, "code", "auto", false, false, 1, 2);
            stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local",
                new SessionTopicState(new SessionPageDto(meta, [.. list], false, [], [], []), new QueueDto("s-ncw-1", 1, []), null)));
        }

        Load(messages);
        Assert.Equal(40, convo.Rows.Count);
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        convo.Rows.CollectionChanged += (_, e) => changes.Add(e.Action);

        Load(messages.Where(m => m.Id != "a3"));

        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove], changes);
        Assert.Equal(39, convo.Rows.Count);
    }

    [Fact]
    public void Thinking_blocks_without_text_are_not_rows_and_unknown_durations_are_not_zero_seconds()
    {
        var stores = Stores();
        var convo = Conversation(stores, new FakeCommands());
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run, RunView.New(run, "s-ncw-1", 1) with { Phase = RunPhase.Running }) });
        stores.Conversations.Update(c => ConversationReducer.ApplyRunEvent(c, "local", "run-1", 1,
            new MessageEndEventDto(Assistant("m1",
                "{\"type\":\"thinking\",\"text\":\"\",\"opaque\":{\"provider\":\"x\",\"data\":{}}}", // 只有透传载体(加密推理 / redacted)
                "{\"type\":\"thinking\",\"text\":\"plan the change\"}", // 上游没给耗时
                "{\"type\":\"thinking\",\"text\":\"check again\",\"durationMs\":0}",
                "{\"type\":\"thinking\",\"text\":\"done\",\"durationMs\":3400}",
                "{\"type\":\"text\",\"text\":\"ok\"}"))));

        var thoughts = convo.Rows.OfType<ThinkingRowViewModel>().ToList();
        Assert.Equal(["plan the change", "check again", "done"], thoughts.Select(t => t.Text));
        Assert.Equal(["m1:k1", "m1:k2", "m1:k3"], thoughts.Select(t => t.Key)); // 下标照旧前进,和流式时的 key 对得上
        Assert.All(thoughts.Take(2), t => Assert.True(t.ShowPlainLabel && !t.ShowDuration && t.Seconds == 0));
        Assert.True(thoughts[2].ShowDuration && !thoughts[2].ShowPlainLabel);
        Assert.Equal(3, thoughts[2].Seconds);
    }

    [Fact]
    public void A_live_tool_whose_environment_carries_only_ids_is_labelled_like_the_project_environment()
    {
        var stores = Stores(running: true);
        var convo = Conversation(stores, new FakeCommands());
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run, RunView.New(run, "s-ncw-1", 1) with { Phase = RunPhase.Running }) });
        // tool_start 只带 id(设备 + 环境),名字和类型是空的
        stores.Conversations.Update(c => ConversationReducer.ApplyRunEvent(c, "local", "run-1", 1, new ToolStartEventDto("c1", "Bash", "{\"command\":\"ls\"}", new EnvRefDto("local", "local", "", ""))));
        stores.Conversations.Update(c => ConversationReducer.ApplyRunEvent(c, "local", "run-1", 2, new ToolStartEventDto("c2", "Bash", "{\"command\":\"ls\"}", new EnvRefDto("local", "dev-box", "", ""))));

        ExpandAllGroups(convo);
        var tools = convo.Rows.OfType<ToolRowViewModel>().ToDictionary(t => t.Row.CallId);
        Assert.Equal("本机 · local", tools["c1"].EnvLabel);
        Assert.False(tools["c1"].ShowsEnv); // 项目所在的本机环境:不在行上画
        // 不是项目环境:id 当名字,照样画出来(离开项目环境的执行必须看得见)
        Assert.Equal("本机 · dev-box", tools["c2"].EnvLabel);
        Assert.True(tools["c2"].ShowsEnv);
        Assert.Equal("本机", EnvBadge.Label(new EnvRefDto("local", "", "", "ssh"), id => id == "local" ? "本机" : id)); // 名字为空不留悬空的「·」
    }

    // ───────────────────────── 「工作区」分组 ─────────────────────────

    private static MessageDto UserMsg(string id, string text) => new(id, "user", 1, false, "[{\"type\":\"text\",\"text\":\"" + text + "\"}]");

    private static MessageDto ToolResults(string id, params (string CallId, bool Error)[] results) =>
        new(id, "user", 2, true, "[" + string.Join(",", results.Select(r => $"{{\"type\":\"tool_result\",\"callId\":\"{r.CallId}\",\"output\":{{\"content\":\"ok\"}},\"isError\":{(r.Error ? "true" : "false")}}}")) + "]");

    private static ClientStores FinishedTurn(bool running = false, bool withFinalText = true)
    {
        var stores = Stores(running: running);
        stores.Conversations.Update(c =>
        {
            c = ConversationReducer.ApplyMessage(c, Session, UserMsg("u1", "fix it"));
            c = ConversationReducer.ApplyMessage(c, Session, Assistant("a1",
                "{\"type\":\"text\",\"text\":\"let me look\"}",
                "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Edit\",\"input\":{\"file_path\":\"/a.cs\",\"old_string\":\"x\",\"new_string\":\"y\"}}",
                "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Bash\",\"input\":{\"command\":\"false\"}}"));
            c = ConversationReducer.ApplyMessage(c, Session, ToolResults("r1", ("c1", false), ("c2", true)));
            return withFinalText ? ConversationReducer.ApplyMessage(c, Session, Assistant("a2", "{\"type\":\"text\",\"text\":\"all done\"}")) : c;
        });
        return stores;
    }

    // ───────────────────────── 失败的 Run ─────────────────────────

    private const string ProviderError = "{\"type\":\"error\",\"error\":{\"code\":\"provider\",\"message\":\"The model cannot turn reasoning off\",\"retryable\":false}}";

    /// <summary>run-1 跑了一个工具后失败(错误落进最后一条助手消息,Run 终态也带着它);<paramref name="retried"/> 时接着 run-2 成功回答。</summary>
    private static ClientStores FailedThenRetried(bool retried)
    {
        var stores = Stores();
        var run1 = new RunRef("local", "run-1");
        stores.Conversations.Update(c =>
        {
            c = ConversationReducer.ApplyMessage(c, Session, UserMsg("u1", "extract it"));
            c = ConversationReducer.ApplyRunStarted(c, run1, "s-ncw-1", 1);
            c = ConversationReducer.ApplyMessage(c, Session, Assistant("a1", "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Read\",\"input\":{\"file_path\":\"/a.txt\"}}"));
            c = ConversationReducer.ApplyMessage(c, Session, ToolResults("r1", ("c1", false)));
            c = ConversationReducer.ApplyMessage(c, Session, Assistant("a2", ProviderError));
            var failed = c.Runs[run1] with
            {
                Phase = RunPhase.Error,
                Settled = true,
                Error = new ErrorDto("provider", "The model cannot turn reasoning off", false),
                // 镜像里还留着一个没落库的调用(消息被丢弃 / 历史被改写):收口的 Run 不能再把它画出来
                Tools = c.Runs[run1].Tools.SetItem("c-stale", new ToolCallView("c-stale", "Bash", "{\"command\":\"wc -l a.txt\"}", ToolCallStatus.Done, "1", null)),
            };
            c = c with { Runs = c.Runs.SetItem(run1, failed) };
            if (!retried)
            {
                return c;
            }

            var run2 = new RunRef("local", "run-2");
            c = ConversationReducer.ApplyMessage(c, Session, UserMsg("u2", "extract it"));
            c = ConversationReducer.ApplyRunStarted(c, run2, "s-ncw-1", 2);
            c = ConversationReducer.ApplyMessage(c, Session, Assistant("a3", "{\"type\":\"text\",\"text\":\"done\"}"));
            return c with { Runs = c.Runs.SetItem(run2, c.Runs[run2] with { Phase = RunPhase.Done, Settled = true }) };
        });
        return stores;
    }

    [Fact]
    public void The_latest_failed_run_shows_one_retryable_card_at_the_end()
    {
        var rows = TranscriptBuilder.Build(FailedThenRetried(retried: false).Conversations.State, Session, null, Now);

        // 消息里的 error 块让给 Run 的那一张;收口的 Run 镜像里没落库的调用不画
        Assert.Equal(["UserRow", "ToolRow", "ErrorRow"], rows.Select(r => r.GetType().Name));
        var card = Assert.IsType<ErrorRow>(rows[^1]);
        Assert.Equal(("run:run-1", true), (card.Key, card.CanRetry));
    }

    [Fact]
    public void A_later_run_clears_the_failed_run_card_and_keeps_the_error_where_it_happened()
    {
        var stores = FailedThenRetried(retried: true);
        var rows = TranscriptBuilder.Build(stores.Conversations.State, Session, null, Now);

        // 旧的失败只剩消息里的 error 块,在它发生的位置(重试之前);末尾是成功的回答,不再钉着旧错误
        Assert.Equal(["UserRow", "ToolRow", "ErrorRow", "UserRow", "AssistantRow"], rows.Select(r => r.GetType().Name));
        Assert.DoesNotContain(rows, r => r.Key.StartsWith("run:", StringComparison.Ordinal));
        Assert.False(Assert.IsType<ErrorRow>(rows[2]).CanRetry);
        Assert.DoesNotContain(rows, r => r is ToolRow { Key: var key } && key.Contains("c-stale", StringComparison.Ordinal));

        // 重试刚发出、还在跑:旧卡片同样不在末尾
        var run3 = new RunRef("local", "run-3");
        stores.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run3, "s-ncw-1", 3));
        Assert.DoesNotContain(TranscriptBuilder.Build(stores.Conversations.State, Session, null, Now), r => r.Key.StartsWith("run:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_finished_turn_folds_everything_but_the_final_text_into_a_work_group()
    {
        var rows = TranscriptBuilder.Build(FinishedTurn().Conversations.State, Session, null, Now, groupFinishedWork: true);

        // 用户消息 → 工作区表头 → 3 个成员(中间的文字、Edit、Bash)→ 最后一段文字
        Assert.Equal(["UserRow", "WorkGroupRow", "AssistantRow", "ToolRow", "ToolRow", "AssistantRow"], rows.Select(r => r.GetType().Name));
        var group = Assert.IsType<WorkGroupRow>(rows[1]);
        Assert.Equal((3, 2, 1), (group.Members, group.Actions, group.Failed));
        Assert.Equal("all done", ((AssistantRow)rows[^1]).Text);
    }

    [Fact]
    public void Grouping_is_opt_in_and_never_hides_unfinished_work()
    {
        // 默认(子代理转录等)不分组
        Assert.DoesNotContain(TranscriptBuilder.Build(FinishedTurn().Conversations.State, Session, null, Now), r => r is WorkGroupRow);
        // 还在跑:不收
        Assert.DoesNotContain(TranscriptBuilder.Build(FinishedTurn(running: true).Conversations.State, Session, null, Now, groupFinishedWork: true), r => r is WorkGroupRow);
        // 没有最后一段文字(停在工具调用上 / 被中止):什么都不藏
        Assert.DoesNotContain(TranscriptBuilder.Build(FinishedTurn(withFinalText: false).Conversations.State, Session, null, Now, groupFinishedWork: true), r => r is WorkGroupRow);
        // 设备断开(状态未知):不收
        Assert.DoesNotContain(TranscriptBuilder.Build(FinishedTurn().Conversations.State, Session, null, Now, deviceUnknown: true, groupFinishedWork: true), r => r is WorkGroupRow);
    }

    [Fact]
    public void A_stale_snapshot_run_id_does_not_keep_a_finished_turn_from_folding()
    {
        // 快照里的 run-1 早就收口了(Store 里是终态):不能再把这一轮当成「还在跑」
        var stores = FinishedTurn(running: true);
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run, "s-ncw-1", 1));
        stores.Conversations.Update(c => c with { Runs = c.Runs.SetItem(run, c.Runs[run] with { Phase = RunPhase.Done, Settled = true }) });

        Assert.Contains(TranscriptBuilder.Build(stores.Conversations.State, Session, null, Now, groupFinishedWork: true), r => r is WorkGroupRow);
    }

    [Fact]
    public void The_conversation_hides_group_members_until_expanded_and_keeps_the_review_tab()
    {
        var convo = Conversation(FinishedTurn(), new FakeCommands());

        // Octopus 方案 A(03 §13.8):中间正文原位保留,连续的 Edit + Bash 直接折叠成统一工作簇 ToolRunGroupRowViewModel(不再套外层 WorkGroupRow)
        Assert.Equal(["UserRowViewModel", "AssistantRowViewModel", "ToolRunGroupRowViewModel", "AssistantRowViewModel"],
            convo.Rows.Select(r => r.GetType().Name));
        Assert.Equal([0, 0, 0, 0], convo.Rows.Select(r => r.GroupDepth));
        Assert.True(convo.HasFileChanges); // 改文件的工具行被收起了,「审查」页签不能跟着消失

        var tools = Assert.IsType<ToolRunGroupRowViewModel>(convo.Rows[2]);
        tools.IsExpanded = true;

        Assert.Equal(6, convo.Rows.Count);
        Assert.Equal([0, 0, 0, 1, 1, 0], convo.Rows.Select(r => r.GroupDepth));
        tools.IsExpanded = false;
        Assert.Equal(4, convo.Rows.Count);
        tools.IsExpanded = true;
        Assert.Equal(6, convo.Rows.Count);
    }

    // ───────────────────────── 连续工具分组 ─────────────────────────

    private static ClientStores RunningTools()
    {
        var stores = Stores(running: true);
        stores.Conversations.Update(c =>
        {
            c = ConversationReducer.ApplyMessage(c, Session, UserMsg("u1", "fix it"));
            c = ConversationReducer.ApplyMessage(c, Session, Assistant("a1",
                "{\"type\":\"text\",\"text\":\"let me look\"}",
                "{\"type\":\"thinking\",\"text\":\"lead\"}",
                "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Read\",\"input\":{\"file_path\":\"/src/a.cs\"}}",
                "{\"type\":\"thinking\",\"text\":\"middle\"}",
                "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Bash\",\"input\":{\"command\":\"dotnet test\"}}",
                "{\"type\":\"tool_call\",\"callId\":\"c3\",\"name\":\"Edit\",\"input\":{\"file_path\":\"/src/b.cs\",\"old_string\":\"x\",\"new_string\":\"y\\nz\"}}",
                "{\"type\":\"thinking\",\"text\":\"trail\"}"));
            return ConversationReducer.ApplyMessage(c, Session, ToolResults("r1", ("c1", false), ("c2", true)));
        });
        return stores;
    }

    [Fact]
    public void Consecutive_tools_fold_into_one_row_while_running_and_name_the_current_action()
    {
        var rows = TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, groupToolRuns: true);

        // Octopus 方案 A(03 §13.8):连续的思考块与工具调用合并为统一工作簇,开头 / 中间 / 结尾的思考块一并收进组内;c3 还没有结果、Run 在跑 = 当前动作
        Assert.Equal(["UserRow", "AssistantRow", "ToolRunGroupRow", "ThinkingRow", "ToolRow", "ThinkingRow", "ToolRow", "ToolRow", "ThinkingRow"],
            rows.Select(r => r.GetType().Name).Where(n => n != "StatusRow"));
        var header = Assert.IsType<ToolRunGroupRow>(rows[2]);
        Assert.Equal("tools:call:c1", header.Key);
        Assert.Equal((6, 3, 3, 1, 1, 1, 0, 0, 1), (header.Members, header.Tools, header.Thoughts, header.Reads, header.Edits, header.Commands, header.Searches, header.Others, header.Failed));
        Assert.Equal((2, 1), (header.Added, header.Removed));
        Assert.Equal(new ToolRunActivity(ToolKind.Edit, "Edit", "/src/b.cs", 3), header.Active);

        // 设备断开:不说「正在」(规则 7)
        Assert.Null(TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, deviceUnknown: true, groupToolRuns: true).OfType<ToolRunGroupRow>().Single().Active);
        // 默认(子代理转录等)不分组
        Assert.DoesNotContain(TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now), r => r is ToolRunGroupRow);
    }

    [Fact]
    public void The_run_header_carries_the_recent_steps_for_the_live_ticker_in_order()
    {
        var header = TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, groupToolRuns: true).OfType<ToolRunGroupRow>().Single();

        // 按出现顺序取最近 5 步(含思考块与工具调用,最新的在最后):lead 被截断,保留 c1、middle、c2、c3、trail
        Assert.Equal(["call:c1", "a1:k1", "call:c2", "call:c3", "a1:k2"], header.Steps.Select(s => s.Key));
        Assert.Equal([ToolRowStatus.Done, ToolRowStatus.Done, ToolRowStatus.Failed, ToolRowStatus.Running, ToolRowStatus.Done], header.Steps.Select(s => s.Status)); // c2 的结果是错误
        Assert.Equal([1, 0, 2, 3, 0], header.Steps.Select(s => s.Index));
        Assert.Equal([false, true, false, false, true], header.Steps.Select(s => s.IsThought));
        Assert.Equal([ToolKind.Read, ToolKind.Other, ToolKind.Command, ToolKind.Edit, ToolKind.Other], header.Steps.Select(s => s.Kind));
        Assert.Equal("/src/b.cs", header.Steps[3].Target);
        Assert.Equal((2, 1), (header.Steps[3].Added, header.Steps[3].Removed));
        Assert.Equal("trail", header.Steps[4].Target);
    }

    [Fact]
    public void The_recent_steps_keep_only_the_last_five_and_do_not_reorder_parallel_tools()
    {
        var stores = Stores(running: true);
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, Assistant("a1",
            Enumerable.Range(1, 7).Select(i => $"{{\"type\":\"tool_call\",\"callId\":\"c{i}\",\"name\":\"Read\",\"input\":{{\"file_path\":\"/f{i}\"}}}}").ToArray())));
        // 后开始的 c6 先结束,c5 还在跑:顺序仍然是出现顺序
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, ToolResults("r1", ("c1", false), ("c2", false), ("c6", false))));

        var header = TranscriptBuilder.Build(stores.Conversations.State, Session, null, Now, groupToolRuns: true).OfType<ToolRunGroupRow>().Single();

        Assert.Equal(7, header.Tools);
        Assert.Equal(["call:c3", "call:c4", "call:c5", "call:c6", "call:c7"], header.Steps.Select(s => s.Key));
        Assert.Equal([3, 4, 5, 6, 7], header.Steps.Select(s => s.Index));
        Assert.Equal([ToolRowStatus.Running, ToolRowStatus.Running, ToolRowStatus.Running, ToolRowStatus.Done, ToolRowStatus.Running], header.Steps.Select(s => s.Status));
    }

    [Fact]
    public void A_disconnected_device_does_not_keep_the_recent_steps_running()
    {
        var header = TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, deviceUnknown: true, groupToolRuns: true).OfType<ToolRunGroupRow>().Single();

        // 规则 7:状态未知,不转圈、不扫光;已有结果的步骤与已落盘的思考块不受影响
        Assert.Equal([ToolRowStatus.Done, ToolRowStatus.Done, ToolRowStatus.Failed, ToolRowStatus.Unknown, ToolRowStatus.Done], header.Steps.Select(s => s.Status));
    }

    [Fact]
    public void A_run_is_live_only_while_a_run_is_active_the_device_is_known_and_nothing_but_thinking_follows()
    {
        // 进行中:Run 在跑,后面只有思考块("trail")
        Assert.True(TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, groupToolRuns: true).OfType<ToolRunGroupRow>().Single().Live);
        // 设备断开(规则 7)
        Assert.False(TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, deviceUnknown: true, groupToolRuns: true).OfType<ToolRunGroupRow>().Single().Live);

        // 工具后面出现了文字:这一串封口了,哪怕 Run 还在跑
        var sealedStores = Stores(running: true);
        sealedStores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, Assistant("a1",
            "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Read\",\"input\":{\"file_path\":\"/a\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Read\",\"input\":{\"file_path\":\"/b\"}}",
            "{\"type\":\"text\",\"text\":\"done reading\"}")));
        Assert.False(TranscriptBuilder.Build(sealedStores.Conversations.State, Session, null, Now, groupToolRuns: true).OfType<ToolRunGroupRow>().Single().Live);

        // 没有 Run 在跑(历史会话)
        var idle = Stores(running: false);
        idle.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, Assistant("a1",
            "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Read\",\"input\":{\"file_path\":\"/a\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Read\",\"input\":{\"file_path\":\"/b\"}}")));
        Assert.False(TranscriptBuilder.Build(idle.Conversations.State, Session, null, Now, groupToolRuns: true).OfType<ToolRunGroupRow>().Single().Live);
    }

    [Fact]
    public void Run_headers_with_the_same_steps_are_equal_so_unchanged_rows_are_not_reapplied()
    {
        TranscriptRow[] Build() => [.. TranscriptBuilder.Build(RunningTools().Conversations.State, Session, null, Now, groupToolRuns: true)];

        Assert.Equal(Build().OfType<ToolRunGroupRow>().Single(), Build().OfType<ToolRunGroupRow>().Single());
    }

    [Fact]
    public void A_single_tool_stays_a_plain_row_and_a_waiting_tool_breaks_the_run()
    {
        var stores = Stores(running: true);
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, Assistant("a1",
            "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Read\",\"input\":{\"file_path\":\"/a\"}}",
            "{\"type\":\"text\",\"text\":\"now the rest\"}",
            "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Read\",\"input\":{\"file_path\":\"/b\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c3\",\"name\":\"Grep\",\"input\":{\"pattern\":\"x\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c4\",\"name\":\"Write\",\"input\":{\"file_path\":\"/x\",\"content\":\"a\"}}")));
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, ToolResults("r1", ("c1", false), ("c2", false), ("c3", false))));
        var approval = new ToolPermissionInteractionDto
        {
            Id = "i1", RunId = "run-1", CallId = "c4", ToolName = "Write", InternalId = "write", InputJson = "{\"file_path\":\"/x\"}",
            Env = new EnvRefDto("local", "local", "", ""), AllowedScopes = ["session"], Version = 1,
        };
        stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(1, [approval])));

        var rows = TranscriptBuilder.Build(stores.Conversations.State, Session, null, Now, groupToolRuns: true);

        // c1 单独一个:原来的单行;c2、c3 成组;等审批的 c4 在组外原位露出
        Assert.Equal(["ToolRow", "AssistantRow", "ToolRunGroupRow", "ToolRow", "ToolRow", "ToolRow", "InteractionRow"], rows.Select(r => r.GetType().Name));
        var header = Assert.IsType<ToolRunGroupRow>(rows[2]);
        Assert.Equal((2, 2, 1, 1, null), (header.Members, header.Tools, header.Reads, header.Searches, header.Active));
        Assert.Equal(ToolRowStatus.WaitingApproval, Assert.IsType<ToolRow>(rows[5]).Status);
    }

    [Fact]
    public void A_finished_turn_nests_tool_groups_inside_the_work_group()
    {
        var rows = TranscriptBuilder.Build(FinishedTurn().Conversations.State, Session, null, Now, groupFinishedWork: true, groupToolRuns: true);

        Assert.Equal(["UserRow", "WorkGroupRow", "AssistantRow", "ToolRunGroupRow", "ToolRow", "ToolRow", "AssistantRow"], rows.Select(r => r.GetType().Name));
        var work = Assert.IsType<WorkGroupRow>(rows[1]);
        Assert.Equal((4, 2, 1), (work.Members, work.Actions, work.Failed)); // 成员数含内层表头
        var tools = Assert.IsType<ToolRunGroupRow>(rows[3]);
        Assert.Equal((2, 1, 1, 1), (tools.Members, tools.Edits, tools.Commands, tools.Failed));
    }

    [Fact]
    public void The_conversation_folds_running_tools_and_keeps_the_header_key_as_the_run_grows()
    {
        var stores = RunningTools();
        var convo = Conversation(stores, new FakeCommands());

        var header = Assert.Single(convo.Rows.OfType<ToolRunGroupRowViewModel>());
        Assert.DoesNotContain(convo.Rows, r => r is ToolRowViewModel);
        Assert.Equal((true, 3, "b.cs"), (header.IsActive, header.ActiveIndex, header.ActiveTarget));
        header.IsExpanded = true;
        Assert.Equal(3, convo.Rows.OfType<ToolRowViewModel>().Count());

        // c3 有了结果:同一个表头(同一个 key、同一个视图模型)不再有当前动作,展开状态不丢
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session, ToolResults("r2", ("c3", false))));
        Assert.Same(header, Assert.Single(convo.Rows.OfType<ToolRunGroupRowViewModel>()));
        Assert.False(header.IsActive);
        Assert.True(header.IsExpanded);
        Assert.Equal(3, convo.Rows.OfType<ToolRowViewModel>().Count());
    }

    [Fact]
    public void Tool_rows_show_status_summary_and_the_execution_environment()
    {
        var stores = Stores();
        var msg = Assistant("m1",
            "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Edit\",\"input\":{\"file_path\":\"/a/b.cs\",\"old_string\":\"x\\ny\",\"new_string\":\"z\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Bash\",\"input\":{\"command\":\"dotnet test\\nsecond line\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c3\",\"name\":\"Bash\",\"input\":{\"command\":\"false\"}}");
        var results = new MessageDto("m2", "user", 2, true,
            "[{\"type\":\"tool_result\",\"callId\":\"c1\",\"output\":{\"content\":\"ok\"},\"isError\":false},{\"type\":\"tool_result\",\"callId\":\"c2\",\"output\":{\"content\":\"line1\\nline2\\nline3\\nline4\\nline5\\nline6\\nline7\\nline8\"},\"isError\":false},{\"type\":\"tool_result\",\"callId\":\"c3\",\"output\":{\"content\":\"exit 1\"},\"isError\":true}]");
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(ConversationReducer.ApplyMessage(c, Session, msg), Session, results));
        var env = new EnvRefDto("local", "dev", "dev", "ssh");

        var rows = TranscriptBuilder.Build(stores.Conversations.State, Session, env, Now).OfType<ToolRow>().ToDictionary(r => r.CallId);

        Assert.Equal((ToolKind.Edit, "/a/b.cs", 1, 2), (rows["c1"].Kind, rows["c1"].Target, rows["c1"].Added, rows["c1"].Removed));
        Assert.Equal(ToolRowStatus.Done, rows["c2"].Status);
        Assert.Equal("dotnet test", rows["c2"].Target); // 命令只取第一行
        Assert.Equal(TranscriptBuilder.PreviewLineLimit, rows["c2"].Preview.Split('\n').Length);
        Assert.Equal(2, rows["c2"].MoreLines);
        Assert.Equal(ToolRowStatus.Failed, rows["c3"].Status);
        Assert.All(rows.Values, r => Assert.Equal(env, r.Env)); // 落库的调用用项目环境兜底:设备 + 环境
    }

    [Fact]
    public void A_waiting_tool_takes_its_environment_from_the_approval_and_the_card_lists_scopes()
    {
        var stores = Stores(running: true);
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session,
            Assistant("m1", "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Write\",\"input\":{\"file_path\":\"/x\",\"content\":\"a\"}}")));
        var approval = new ToolPermissionInteractionDto
        {
            Id = "i1", RunId = "run-1", CallId = "c1", ToolName = "Write", InternalId = "write", InputJson = "{\"file_path\":\"/x\"}",
            Env = new EnvRefDto("local", "dev", "dev", "ssh"), AllowedScopes = ["session", "project"], Version = 3,
        };
        stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(1, [approval])));

        var rows = TranscriptBuilder.Build(stores.Conversations.State, Session, null, Now);

        var tool = rows.OfType<ToolRow>().Single();
        Assert.Equal(ToolRowStatus.WaitingApproval, tool.Status);
        Assert.Equal("dev", tool.Env?.Environment);
        Assert.IsType<InteractionRow>(rows[^1]);
    }

    // ───────────────────────── 交互 ─────────────────────────

    private static (ConversationViewModel Convo, FakeCommands Commands, InteractionRowViewModel Card) WithApproval()
    {
        var stores = Stores(running: true);
        var commands = new FakeCommands();
        var convo = Conversation(stores, commands);
        var approval = new ToolPermissionInteractionDto
        {
            Id = "i1", RunId = "run-1", CallId = "c1", ToolName = "Bash", InternalId = "bash", InputJson = "{\"command\":\"rm -rf out\"}",
            Env = new EnvRefDto("local", "local", "local", "local"), AllowedScopes = ["session", "project", "global"], Risk = "dangerous", Version = 7,
        };
        stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(1, [approval])));
        return (convo, commands, Assert.IsType<InteractionRowViewModel>(convo.Rows.Single(r => r is InteractionRowViewModel)));
    }

    [Fact]
    public async Task Approval_card_answers_allow_once_always_with_scope_and_deny()
    {
        var (_, commands, card) = WithApproval();
        Assert.Equal("本机 · local", card.EnvLabel);
        Assert.True(card.IsDangerous);
        Assert.Equal("rm -rf out", card.Target);

        await card.AllowOnceCommand.ExecuteAsync(null);
        Assert.Equal(PermissionChoices.AllowOnce, Assert.IsType<ToolPermissionResponseDto>(commands.LastResponse).Choice);

        card.SelectedScope = "project";
        await card.AlwaysAllowCommand.ExecuteAsync(null);
        var always = Assert.IsType<ToolPermissionResponseDto>(commands.LastResponse);
        Assert.Equal((PermissionChoices.AllowAlways, "project"), (always.Choice, always.Scope));

        await card.DenyCommand.ExecuteAsync(null);
        Assert.Equal(PermissionChoices.Deny, Assert.IsType<ToolPermissionResponseDto>(commands.LastResponse).Choice);
    }

    [Fact]
    public async Task Answering_an_interaction_another_device_already_handled_shows_who_and_when()
    {
        var (convo, commands, card) = WithApproval();
        var at = Now.AddMinutes(-2).ToUnixTimeMilliseconds();
        commands.RespondResult = new InteractionResult(InteractionOutcome.AlreadyHandled, new ResolutionDto("i1", "run-1", "tool_permission", 7, "answered", "phone-9f3a", at, 2));

        await card.AllowOnceCommand.ExecuteAsync(null);

        var notice = Assert.Single(convo.Notices);
        Assert.Equal(("phone-9f3a", false), (notice.ResolvedBy, notice.Aborted));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(at), notice.At);
        Assert.Null(card.Problem);
    }

    [Fact]
    public void Stale_and_invalid_answers_keep_the_card_and_report_the_problem()
    {
        var (_, _, card) = WithApproval();

        card.ApplyOutcome(new InteractionResult(InteractionOutcome.Stale, null, 9));
        Assert.Equal(InteractionOutcome.Stale, card.Problem);
        card.ApplyOutcome(new InteractionResult(InteractionOutcome.Answered));
        Assert.Null(card.Problem);
    }

    [Fact]
    public void A_handled_interaction_card_leaves_with_motion_but_a_session_switch_does_not()
    {
        var approval = new ToolPermissionInteractionDto
        {
            Id = "i1", RunId = "run-1", CallId = "c1", ToolName = "Bash", InternalId = "bash", InputJson = "{\"command\":\"ls\"}",
            Env = new EnvRefDto("local", "local", "local", "local"), AllowedScopes = ["session"], Version = 7,
        };
        (ClientStores Stores, ConversationViewModel Convo, InteractionRowViewModel Card) rig()
        {
            var stores = Stores(running: true);
            var convo = Conversation(stores, new FakeCommands());
            stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(1, [approval])));
            return (stores, convo, convo.Rows.OfType<InteractionRowViewModel>().Single());
        }

        var (stores, convo, card) = rig();
        stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(2, [])));
        Assert.DoesNotContain(card, convo.Rows);
        Assert.True(card.LeavesWithMotion); // 审批处理完:卡片退场(docs/design/03 §13.11)

        var (otherStores, other, otherCard) = rig();
        otherStores.Selection.Update(_ => new SelectionState(Project, "s-elsewhere"));
        Assert.DoesNotContain(otherCard, other.Rows);
        Assert.False(otherCard.LeavesWithMotion); // 换会话:整页替换,不播退场
    }

    [Fact]
    public async Task Ask_user_card_collects_selected_options_and_freeform_text()
    {
        var stores = Stores(running: true);
        var commands = new FakeCommands();
        var convo = Conversation(stores, commands);
        var ask = new AskUserInteractionDto
        {
            Id = "i2", RunId = "run-1", Version = 4,
            Questions = [new AskUserQuestionDto("H", "Which?", [new AskUserOptionDto("a"), new AskUserOptionDto("b")], MultiSelect: true, AllowFreeform: true)],
        };
        stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(1, [ask])));
        var card = convo.Rows.OfType<InteractionRowViewModel>().Single();

        var question = card.Questions[0];
        question.Toggle(question.Options[1]);
        question.Freeform = "  other  ";
        await card.SubmitAnswersCommand.ExecuteAsync(null);

        Assert.Equal(["b", "other"], Assert.Single(Assert.IsType<AskUserResponseDto>(commands.LastResponse).Answers!).Values);
        await card.DismissAskCommand.ExecuteAsync(null);
        Assert.Null(Assert.IsType<AskUserResponseDto>(commands.LastResponse).Answers); // 关掉框不是回答
    }

    // ───────────────────────── 设备断开 ─────────────────────────

    [Fact]
    public void Subagent_cards_freeze_when_the_device_disconnects()
    {
        var stores = Stores(running: true);
        var convo = Conversation(stores, new FakeCommands());
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(c, Session,
            Assistant("m1", "{\"type\":\"tool_call\",\"callId\":\"k1\",\"name\":\"Task\",\"input\":{\"subagent_type\":\"x\",\"description\":\"d\"}}")));
        var record = new SubagentRecord("s-ncw-1", "k1", "x", "d", SubagentStatus.Running, Now.AddMinutes(-1), null, 3, "Grep") { ChildRunId = "child" };
        var entry = new SubagentEntry(new SubagentRef("local", "s-ncw-1", "k1"), record, SubagentTelemetry.Empty, 1);
        stores.Conversations.Update(c => c with { Subagents = c.Subagents.SetItem(entry.Ref, entry) });
        Assert.True(convo.NeedsTick);
        Assert.True(Assert.IsType<SubagentRowViewModel>(convo.Rows.Single(r => r is SubagentRowViewModel)).IsActive);

        stores.Workspace.Update(w => w with { Devices = w.Devices.SetItem("local", w.Devices["local"] with { Connection = DeviceConnection.Offline }) });
        stores.Conversations.Update(c => ConversationReducer.MarkDeviceUnknown(c, "local"));

        var card = convo.Rows.OfType<SubagentRowViewModel>().Single();
        Assert.True(card.IsUnknown);
        Assert.False(card.IsActive);
        Assert.False(card.CanStop);
        Assert.False(convo.NeedsTick);
        Assert.Contains(convo.Rows, r => r is StatusRowViewModel { IsUnknown: true });
    }

    [Fact]
    public async Task Denial_passes_feedback_reason_and_plan_approval_supports_new_session()
    {
        var (convo, commands, card) = WithApproval();
        card.Feedback = "use a safer command";
        await card.DenyCommand.ExecuteAsync(null);
        var deny = Assert.IsType<ToolPermissionResponseDto>(commands.LastResponse);
        Assert.Equal((PermissionChoices.Deny, "use a safer command"), (deny.Choice, deny.Reason));

        var plan = new PlanApprovalInteractionDto
        {
            Id = "p1", RunId = "run-1", Plan = "1. Step", PlanId = "plan-1", Path = "plan.md", Version = 2,
        };
        var stores = Stores(running: true);
        var planCmds = new FakeCommands();
        var planConvo = Conversation(stores, planCmds);
        stores.Conversations.Update(c => ConversationReducer.ApplyInteractions(c, "local", new InteractionsDto(1, [plan])));
        var planCard = planConvo.Rows.OfType<InteractionRowViewModel>().Single();

        await planCard.ApprovePlanNewSessionCommand.ExecuteAsync(null);
        Assert.Equal("approveNewSession", Assert.IsType<PlanApprovalResponseDto>(planCmds.LastResponse).Action);
        Assert.Equal(["local:s-plan-exec:plan-1:code"], planCmds.ExecutedPlans);
        Assert.Equal("s-plan-exec", stores.Selection.State.SessionId);
    }

    [Fact]
    public void Tool_row_opens_workspace_file_only_for_file_operations_inside_project()
    {
        var stores = Stores();
        var convo = Conversation(stores, new FakeCommands());
        var tabs = new FakeFileTabs();
        convo.FileTabs = tabs;

        var msg = Assistant("m1",
            "{\"type\":\"tool_call\",\"callId\":\"c1\",\"name\":\"Read\",\"input\":{\"file_path\":\"/Users/token/code/NextCoWork/src/a.cs\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c2\",\"name\":\"Edit\",\"input\":{\"file_path\":\"/tmp/outside.cs\",\"old_string\":\"a\",\"new_string\":\"b\"}}",
            "{\"type\":\"tool_call\",\"callId\":\"c3\",\"name\":\"Bash\",\"input\":{\"command\":\"git status\"}}");
        var results = new MessageDto("m2", "user", 2, true,
            "[{\"type\":\"tool_result\",\"callId\":\"c1\",\"output\":{\"content\":\"ok\"},\"isError\":false},{\"type\":\"tool_result\",\"callId\":\"c2\",\"output\":{\"content\":\"ok\"},\"isError\":false},{\"type\":\"tool_result\",\"callId\":\"c3\",\"output\":{\"content\":\"ok\"},\"isError\":false}]");
        stores.Conversations.Update(c => ConversationReducer.ApplyMessage(ConversationReducer.ApplyMessage(c, Session, msg), Session, results));

        ExpandAllGroups(convo);

        var tools = convo.Rows.OfType<ToolRowViewModel>().ToDictionary(t => t.Row.CallId);
        Assert.True(tools["c1"].CanOpenFile);
        Assert.False(tools["c2"].CanOpenFile);
        Assert.False(tools["c3"].CanOpenFile);

        tools["c1"].OpenFileCommand.Execute(null);
        Assert.Equal([(Project, "src/a.cs", null)], tabs.Opened);
    }

    [Fact]
    public void Active_run_between_turns_shows_generating_status_and_retry_exposes_delay_seconds()
    {
        var stores = Stores(running: true);
        var convo = Conversation(stores, new FakeCommands());

        // 运行中但既无流式字 / 思考、也无运行中工具 / 审批:末尾出现 Generating 提示
        var status = Assert.IsType<StatusRowViewModel>(Assert.Single(convo.Rows));
        Assert.True(status.IsGenerating);

        // 一旦有了思考流式内容,不再额外加 Generating 状态行,折叠态提供单行 LivePreview
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => c with
        {
            Runs = c.Runs.SetItem(run, RunView.New(run, "s-ncw-1", 1) with
            {
                Phase = RunPhase.Running,
                Thinking = ImmutableDictionary<string, string>.Empty.Add("m1", "First line\nAnalyzing the build error\n"),
            }),
        });
        var thinking = Assert.IsType<ThinkingRowViewModel>(Assert.Single(convo.Rows));
        Assert.True(thinking.ShowCollapsedPreview);
        Assert.Equal("Analyzing the build error", thinking.LivePreview);

        // 重试带着延迟秒数
        stores.Conversations.Update(c => c with
        {
            Runs = c.Runs.SetItem(run, c.Runs[run] with { Retry = new ProviderRetryEventDto(2, 2500, "overloaded") }),
        });
        var retryStatus = Assert.IsType<StatusRowViewModel>(convo.Rows[^1]);
        Assert.True(retryStatus.HasDelay);
        Assert.Equal(3, retryStatus.DelaySeconds);
    }

    [Fact]
    public void Generating_follows_the_device_run_index_and_is_not_blocked_by_leftovers_of_finished_runs()
    {
        // issue #200:设备说会话在跑(停止按钮亮着),但快照里没有活动 Run、Run 镜像还没到 —— 也要有「生成中」
        var stores = Stores(running: false);
        var convo = Conversation(stores, new FakeCommands());
        Assert.Empty(convo.Rows);

        stores.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with
            {
                Index = new ActiveRunIndex("local", [new ActiveRun("local", "run-1", "s-ncw-1", "nextcowork", 0)]) { Rev = 2 },
            }),
        });
        Assert.True(Assert.IsType<StatusRowViewModel>(Assert.Single(convo.Rows)).IsGenerating);

        // 之前失败收口的 Run 残留着「运行中」的工具和重试状态:不能压住这一轮的「生成中」,也不能显示成「正在重试」
        var old = new RunRef("local", "run-0");
        stores.Conversations.Update(c => c with
        {
            Runs = c.Runs.SetItem(old, RunView.New(old, "s-ncw-1", 1) with
            {
                Phase = RunPhase.Aborted,
                Retry = new ProviderRetryEventDto(1, 1000, "overloaded"),
                Tools = ImmutableDictionary<string, ToolCallView>.Empty.Add("c1", new ToolCallView("c1", "Bash", "{}", ToolCallStatus.Running, null, null)),
            }),
        });
        var status = Assert.IsType<StatusRowViewModel>(convo.Rows[^1]);
        Assert.True(status.IsGenerating);
    }

    [Fact]
    public async Task Has_more_history_exposes_load_earlier_row_at_top_and_prepends_older_turns()
    {
        var stores = Stores();
        var meta = new SessionDto("s-ncw-1", "nextcowork", null, "user", "t", null, "opus", null, "code", "auto", false, false, 1, 2);
        stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local",
            new SessionTopicState(new SessionPageDto(meta, [UserMsg("u2", "second"), Assistant("a2", "{\"type\":\"text\",\"text\":\"reply 2\"}")], true, [], [], []),
                new QueueDto("s-ncw-1", 1, []), null)));

        var commands = new FakeCommands
        {
            OnLoadEarlier = (session, before, _) =>
            {
                stores.Conversations.Update(c => ConversationReducer.PrependPage(c, session.DeviceId, session.SessionId, before,
                    new SessionPageDto(meta, [UserMsg("u1", "first"), Assistant("a1", "{\"type\":\"text\",\"text\":\"reply 1\"}")], false, [], [], [])));
                return Task.FromResult(true);
            },
        };
        var convo = Conversation(stores, commands);

        Assert.True(convo.HasMoreHistory);
        var loadRow = Assert.IsType<LoadEarlierRowViewModel>(convo.Rows[0]);

        await loadRow.LoadCommand.ExecuteAsync(null);

        Assert.Equal(["loadEarlier:u2:50"], commands.Calls);
        Assert.False(convo.HasMoreHistory);
        Assert.DoesNotContain(convo.Rows, r => r is LoadEarlierRowViewModel);
        Assert.Equal(["first", "second"], convo.Rows.OfType<UserRowViewModel>().Select(u => u.Text));
    }

    [Fact]
    public void Gateway_origin_is_surfaced_on_user_rows_and_session_summaries()
    {
        var stores = Stores();
        var meta = new SessionDto("s-ncw-1", "nextcowork", null, "gateway", "t", null, "opus", null, "code", "auto", false, false, 1, 2);
        var gwMsg = new MessageDto("u-gw", "user", 1, false, """[{"type":"text","text":"from api"}]""", """{"input":{"origin":"gateway"}}""");
        var manualMsg = UserMsg("u-chat", "from user");
        stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local",
            new SessionTopicState(new SessionPageDto(meta, [gwMsg, manualMsg], false, [], [], []), new QueueDto("s-ncw-1", 1, []), null)));

        var convo = Conversation(stores, new FakeCommands());
        var users = convo.Rows.OfType<UserRowViewModel>().ToList();
        Assert.Equal([true, false], users.Select(u => u.IsFromGateway));

        var ws = SessionListReducer.ApplyList(WorkspaceState.Empty, Project, [new SessionListItemDto("s-ncw-1", "t", 2, false, false, false, false, "gateway")]);
        Assert.Equal("gateway", Assert.Single(ws.Sessions).Origin);
    }
}
