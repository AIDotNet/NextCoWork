using System.Collections.Immutable;
using Ncw.Client.Actions;
using Ncw.Client.Mock;
using Ncw.Client.Stores;
using Ncw.Client.ViewModels;
using Ncw.Core.Domain;
using Ncw.Protocol.Methods;

namespace Ncw.Client.Tests;

/// <summary>
/// Octopus 第二阶段对齐(docs/design/03 §13.8)的客户端 ViewModel 单测:
/// 引用卡片、输入历史导航、一键循环/步进思考强度、模式切换、模型收藏、排队托盘、
/// 以及运行中实况耗时/断线归零(规则 7)与计划全屏预览状态。
/// </summary>
public sealed class ComposerOctopusTests : IDisposable
{
    private static readonly SessionRef SessionA = new("local", "s-oct-a");
    private static readonly SessionRef SessionB = new("local", "s-oct-b");
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly List<string> _pinnedInTest = [];

    public void Dispose()
    {
        var composer = new ComposerViewModel(new FakeCommands());
        foreach (var key in _pinnedInTest)
        {
            if (composer.IsModelPinned(key))
            {
                composer.TogglePinModel(key);
            }
        }
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeCommands : IConversationCommands
    {
        public List<(SessionRef Session, string Text, SendOptionsDto Options)> Sent { get; } = [];
        public List<(SessionRef Session, string ItemId)> RemovedQueue { get; } = [];

        public Task<SendResult> SendAsync(SessionRef session, string text, SendOptionsDto options, CancellationToken ct = default)
        {
            Sent.Add((session, text, options));
            return Task.FromResult(new SendResult(SendOutcome.Started));
        }

        public Task<bool> EnqueueAsync(SessionRef session, string text, SendOptionsDto options, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SteerAsync(SessionRef session, string text, SendOptionsDto options, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AbortAsync(RunRef run, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> PromoteQueuedAsync(SessionRef session, string itemId, CancellationToken ct = default) => Task.FromResult(true);

        public Task<bool> RemoveQueuedAsync(SessionRef session, string itemId, CancellationToken ct = default)
        {
            RemovedQueue.Add((session, itemId));
            return Task.FromResult(true);
        }

        public Task<InteractionResult> RespondAsync(string deviceId, InteractionDto interaction, InteractionResponseDto response, CancellationToken ct = default) =>
            Task.FromResult(new InteractionResult(InteractionOutcome.Answered));

        public Task<SessionRef?> CreateSessionAsync(ProjectRef project, string? model = null, CancellationToken ct = default) => Task.FromResult<SessionRef?>(null);
        public Task<bool> SetModelAsync(SessionRef session, string alias, string? providerId, string? defaultForWorkspace = null, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetPermissionModeAsync(SessionRef session, string mode, string? activeRunId = null, string? defaultForWorkspace = null, CancellationToken ct = default) => Task.FromResult(true);
    }

    private static readonly ModelOptionDto[] Options =
    [
        new("anthropic", "Anthropic", "opus", "Claude Opus", "claude-opus", 200_000, 32_000, true, true, true, true, "effort", ["low", "medium", "high", "max"], "anthropic"),
        new("anthropic", "Anthropic", "haiku", "Claude Haiku", "claude-haiku", 200_000, 16_000, true, true, true, true, null, null, "anthropic"),
    ];

    private static SessionDto Meta(SessionRef session, string model = "opus", string mode = "code") =>
        new(session.SessionId, "ws", null, "user", "t", null, model, "anthropic", mode, "auto", false, false, 1, 2, "ask");

    private static void Show(ComposerViewModel composer, SessionRef session, SessionDto? meta = null, QueueDto? queue = null, string? activeRunId = null) =>
        composer.Update(session, meta ?? Meta(session), queue, activeRunId, activeRunId is null ? SessionActivity.Idle : SessionActivity.Running, DeviceConnection.Connected, "owner", Options);

    [Fact]
    public async Task Quotes_compose_markdown_blockquotes_stay_per_session_and_clear_on_send()
    {
        var commands = new FakeCommands();
        var composer = new ComposerViewModel(commands);
        Show(composer, SessionA);

        var quoteAddedCount = 0;
        composer.QuoteAdded += () => quoteAddedCount++;

        composer.AddQuote("   "); // 空白引用忽略
        Assert.False(composer.HasQuotes);
        Assert.Equal(0, quoteAddedCount);

        composer.AddQuote("first line\nsecond line");
        Assert.True(composer.HasQuotes);
        Assert.Equal(1, quoteAddedCount);
        Assert.Equal("first line second line", composer.Quotes[0].Preview);
        Assert.Equal(ComposerPrimary.Send, composer.State.Primary); // 仅引用也可发送

        // 切到会话 B:不串会话;切回 A:引用还在
        Show(composer, SessionB);
        Assert.False(composer.HasQuotes);
        Show(composer, SessionA);
        Assert.Single(composer.Quotes);

        composer.Draft = "请解释这一段";
        await composer.SubmitCommand.ExecuteAsync(null);

        Assert.Single(commands.Sent);
        Assert.Equal(string.Join(Environment.NewLine, "> first line", "> second line", "", "请解释这一段"), commands.Sent[0].Text);
        Assert.False(composer.HasQuotes);
        Assert.Equal("", composer.Draft);
    }

    [Fact]
    public void Prompt_history_navigates_up_and_down_from_empty_draft_and_ignores_non_empty_draft()
    {
        var composer = new ComposerViewModel(new FakeCommands());
        Show(composer, SessionA);
        composer.SetHistory(["first prompt", "second prompt", "third prompt"]);

        // 正在打字(草稿非空)时不拦截 ↑,避免误覆盖草稿
        composer.Draft = "in-progress draft";
        Assert.False(composer.NavigateHistoryUp());
        Assert.Equal("in-progress draft", composer.Draft);

        // 草稿为空时按 ↑ 依次回溯历史,按 ↓ 前进并还原空草稿
        composer.Draft = "";
        Assert.True(composer.NavigateHistoryUp());
        Assert.Equal("third prompt", composer.Draft);
        Assert.True(composer.NavigateHistoryUp());
        Assert.Equal("second prompt", composer.Draft);
        Assert.True(composer.NavigateHistoryUp());
        Assert.Equal("first prompt", composer.Draft);
        Assert.False(composer.NavigateHistoryUp()); // 已到最早一条

        Assert.True(composer.NavigateHistoryDown());
        Assert.Equal("second prompt", composer.Draft);
        Assert.True(composer.NavigateHistoryDown());
        Assert.Equal("third prompt", composer.Draft);
        Assert.True(composer.NavigateHistoryDown());
        Assert.Equal("", composer.Draft);
        Assert.False(composer.NavigateHistoryDown()); // 回到草稿后再往下无动作
    }

    [Fact]
    public void Thinking_controls_cycle_step_and_reflect_signal_bars()
    {
        var composer = new ComposerViewModel(new FakeCommands());
        Show(composer, SessionA, Meta(SessionA, "opus"));

        Assert.True(composer.CanThink);
        Assert.Equal(["auto", "low", "medium", "high", "max"], composer.ThinkingChoices);

        composer.ThinkingIndex = 0; // auto
        Assert.Equal("auto", composer.Thinking);
        Assert.Equal(2, composer.ThinkingBarCount);
        Assert.True(composer.IsEffortBar2On);
        Assert.False(composer.IsEffortBar3On);

        composer.CycleThinkingCommand.Execute(null); // low
        Assert.Equal("low", composer.Thinking);
        Assert.Equal(1, composer.ThinkingBarCount);
        Assert.True(composer.IsEffortBar1On);
        Assert.False(composer.IsEffortBar2On);

        Assert.True(composer.StepThinking(2)); // high
        Assert.Equal("high", composer.Thinking);
        Assert.Equal(3, composer.ThinkingBarCount);
        Assert.True(composer.IsEffortBar3On);
        Assert.False(composer.IsEffortBar4On);

        Assert.True(composer.StepThinking(1)); // max
        Assert.Equal("max", composer.Thinking);
        Assert.Equal(4, composer.ThinkingBarCount);
        Assert.True(composer.IsEffortBar4On);
        Assert.False(composer.StepThinking(1)); // 已到最高档

        composer.CycleThinkingCommand.Execute(null); // 绕回 auto
        Assert.Equal("auto", composer.Thinking);

        // 切到不支持思考的模型:CanThink 为假,刻度 0
        composer.PickModelCommand.Execute(composer.Models.Single(m => m.Alias == "haiku"));
        Assert.False(composer.CanThink);
        Assert.Equal(0, composer.ThinkingBarCount);
        Assert.False(composer.StepThinking(1));
    }

    [Fact]
    public async Task Queue_tray_tracks_positions_collapsed_preview_and_clear_all()
    {
        var commands = new FakeCommands();
        var composer = new ComposerViewModel(commands);
        var queue = new QueueDto(SessionA.SessionId, 1,
        [
            new QueueItemDto("q1", [new InputPartDto(InputPartKinds.Text, "先跑单元测试")], QueueStates.Pending, 0, 100, null, new SendOptionsDto("opus")),
            new QueueItemDto("q2", [new InputPartDto(InputPartKinds.Text, "再构建安装包")], QueueStates.Pending, 1, 200, null, new SendOptionsDto("opus")),
        ]);
        Show(composer, SessionA, queue: queue, activeRunId: "run-1");

        Assert.Equal(2, composer.QueueCount);
        Assert.True(composer.IsQueueExpanded);
        Assert.False(composer.ShowCollapsedQueuePreview);
        Assert.Equal("先跑单元测试", composer.FirstQueuedPreview);
        Assert.Equal((1, true, "1"), (composer.Queue[0].Position, composer.Queue[0].IsNext, composer.Queue[0].PositionText));
        Assert.Equal((2, false, "2"), (composer.Queue[1].Position, composer.Queue[1].IsNext, composer.Queue[1].PositionText));

        composer.ToggleQueueExpandedCommand.Execute(null);
        Assert.False(composer.IsQueueExpanded);
        Assert.True(composer.ShowCollapsedQueuePreview);

        await composer.ClearQueueCommand.ExecuteAsync(null);
        Assert.Equal([(SessionA, "q1"), (SessionA, "q2")], commands.RemovedQueue);
    }

    [Fact]
    public void Pinning_a_model_toggles_state_and_raises_change_event()
    {
        var composer = new ComposerViewModel(new FakeCommands());
        const string key = "anthropic:opus";
        _pinnedInTest.Add(key);

        var events = 0;
        composer.PinnedModelsChanged += () => events++;

        Assert.False(composer.IsModelPinned(key));
        composer.TogglePinModel(key);
        Assert.True(composer.IsModelPinned(key));
        Assert.Equal(1, events);

        composer.TogglePinModel(key);
        Assert.False(composer.IsModelPinned(key));
        Assert.Equal(2, events);
    }

    [Fact]
    public void Live_elapsed_timer_ticks_while_running_and_resets_when_disconnected()
    {
        var clock = new MutableClock(T0);
        var stores = MockWorkspace.Create(T0);
        var project = new ProjectRef("local", "nextcowork");
        stores.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with
            {
                Role = "owner",
                Index = new ActiveRunIndex("local", [new ActiveRun("local", "run-1", SessionA.SessionId, "nextcowork", 0)]) { Rev = 1 },
            }),
        });
        var page = new SessionPageDto(Meta(SessionA), [new MessageDto("u1", "user", T0.ToUnixTimeMilliseconds(), false, "[{\"type\":\"text\",\"text\":\"hi\"}]")], false, [], [], []);
        stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local", new SessionTopicState(page, new QueueDto(SessionA.SessionId, 1, []), "run-1")));
        var run = new RunRef("local", "run-1");
        stores.Conversations.Update(c => ConversationReducer.ApplyRunStarted(c, run, SessionA.SessionId, 1));
        stores.Selection.Update(_ => new SelectionState(project, SessionA.SessionId));

        var conversation = new ConversationViewModel(stores, new FakeCommands(), clock: clock);
        Assert.True(conversation.IsRunning);
        Assert.True(conversation.NeedsTick);
        Assert.False(conversation.HasLiveElapsed);

        clock.Now = T0.AddSeconds(7);
        conversation.Tick();
        Assert.True(conversation.HasLiveElapsed);
        Assert.Equal("7s", conversation.LiveElapsedText);
        Assert.Equal(1, conversation.LivePhraseIndex); // 7 / 5 = 1

        clock.Now = T0.AddSeconds(65);
        conversation.Tick();
        Assert.Equal("1:05", conversation.LiveElapsedText);

        // 规则 7:设备断开后不再继续计时,计时归零
        stores.Workspace.Update(w => w with
        {
            Devices = w.Devices.SetItem("local", w.Devices["local"] with { Connection = DeviceConnection.Offline }),
        });
        Assert.False(conversation.HasLiveElapsed);
        Assert.Equal("", conversation.LiveElapsedText);
    }

    [Fact]
    public void Plan_preview_and_quote_selection_commands_update_state()
    {
        var stores = MockWorkspace.Create(T0);
        var project = new ProjectRef("local", "nextcowork");
        var page = new SessionPageDto(Meta(SessionA), [], false, [], [], []);
        stores.Conversations.Update(c => ConversationReducer.ApplySession(c, "local", new SessionTopicState(page, new QueueDto(SessionA.SessionId, 1, []), null)));
        stores.Selection.Update(_ => new SelectionState(project, SessionA.SessionId));

        var conversation = new ConversationViewModel(stores, new FakeCommands(), clock: new MutableClock(T0));

        Assert.False(conversation.HasPlanPreview);
        conversation.OpenPlanPreviewCommand.Execute("# 计划\n\n- 第一步");
        Assert.True(conversation.HasPlanPreview);
        Assert.Equal("# 计划\n\n- 第一步", conversation.PlanPreviewMarkdown);

        conversation.ClosePlanPreviewCommand.Execute(null);
        Assert.False(conversation.HasPlanPreview);
        Assert.Null(conversation.PlanPreviewMarkdown);

        conversation.QuoteSelectionCommand.Execute("选中的正文");
        Assert.Single(conversation.Composer.Quotes);
        Assert.Equal("选中的正文", conversation.Composer.Quotes[0].Text);
    }
}
