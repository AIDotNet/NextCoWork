using Ncw.Client.Stores;
using Ncw.Client.Transcript;
using Ncw.Protocol.Methods;

namespace Ncw.Client.Tests;

/// <summary>
/// 处理完的交互留下的摘要行(docs/design/03 §13.12):Run 事件流里的 <c>interaction_request</c> / <c>interaction_resolved</c> 折进 Run 镜像,
/// 转录在发起它的工具调用后面插一行;重放 / 旧快照不抹掉结局(规则 6);认不出挂在哪个调用上就不画。
/// </summary>
public class ResolvedInteractionSummaryTests
{
    private const string Device = "dev-1";
    private static readonly RunRef Run = new(Device, "r1");
    private static readonly SessionRef Session = new(Device, "s1");
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    private static ConversationState WithSession() => ConversationReducer.ApplySession(ConversationState.Empty, Device,
        new SessionTopicState(new SessionPageDto(new SessionDto("s1", "w1", null, "chat", "t", null, "sonnet", null, "code", "auto", false, false, 1, 1), [], false, [], [], []),
            new QueueDto("s1", 0, []), null));

    private static ConversationState Apply(ConversationState state, long seq, RunEventDto ev) => ConversationReducer.ApplyRunEvent(state, Device, "r1", seq, ev);

    private static ToolPermissionInteractionDto Permission(string id, string callId) => new()
    {
        Id = id, RunId = "r1", CallId = callId, ToolName = "Bash", InternalId = "bash", InputJson = "{\"command\":\"ls\"}",
        Env = new EnvRefDto(Device, "local", "local", "local"), AllowedScopes = ["session", "project"], Version = 1, CreatedAt = 10,
    };

    private static AskUserInteractionDto Ask(string id) => new()
    {
        Id = id, RunId = "r1", Version = 1, CreatedAt = 20,
        Questions = [new AskUserQuestionDto("H", "Which?", [new AskUserOptionDto("a"), new AskUserOptionDto("b")], MultiSelect: true, AllowFreeform: true)],
    };

    private static ResolutionDto Resolved(string id, string status = "answered") => new(id, "r1", "x", 1, status, "client-a", 1000, 2);

    private static ConversationState Started()
    {
        var state = WithSession();
        return Apply(state, 1, new RunStartEventDto("r1", "s1", "sonnet"));
    }

    private static List<TranscriptRow> Build(ConversationState state, bool groupToolRuns = false) =>
        [.. TranscriptBuilder.Build(state, Session, null, Now, groupToolRuns: groupToolRuns)];

    [Fact]
    public void An_answered_approval_leaves_a_summary_right_after_its_tool_call()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("c1", "Bash", "{\"command\":\"ls\"}"));
        state = Apply(state, 3, new InteractionRequestEventDto(Permission("i1", "c1")));
        Assert.DoesNotContain(Build(state), r => r is InteractionSummaryRow); // 还没处理:只有卡片(卡片来自 interactions 主题)

        state = Apply(state, 4, new InteractionResolvedEventDto(Resolved("i1"), new ToolPermissionResponseDto(PermissionChoices.AllowAlways, "project")));
        var rows = Build(state);
        var tool = rows.FindIndex(r => r is ToolRow { CallId: "c1" });
        var summary = Assert.IsType<InteractionSummaryRow>(rows[tool + 1]);
        Assert.Equal((ResolvedOutcome.AllowedAlways, "project", "i:i1:done"), (summary.Outcome, summary.Scope, summary.Key));
    }

    [Fact]
    public void A_still_pending_interaction_has_no_summary_even_if_a_resolution_was_seen()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("c1", "Bash", "{}"));
        state = Apply(state, 3, new InteractionRequestEventDto(Permission("i1", "c1")));
        state = Apply(state, 4, new InteractionResolvedEventDto(Resolved("i1"), new ToolPermissionResponseDto(PermissionChoices.Deny, Reason: "too risky\nmore")));
        state = ConversationReducer.ApplyInteractions(state, Device, new InteractionsDto(3, [Permission("i1", "c1")]));
        Assert.DoesNotContain(Build(state), r => r is InteractionSummaryRow);

        state = ConversationReducer.ApplyInteractions(state, Device, new InteractionsDto(4, []));
        var summary = Assert.Single(Build(state).OfType<InteractionSummaryRow>());
        Assert.Equal((ResolvedOutcome.Denied, "too risky"), (summary.Outcome, summary.Detail)); // 理由只取第一行
    }

    [Fact]
    public void A_question_is_anchored_to_the_running_ask_tool_and_shows_the_answers()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("q1", ConversationReducer.AskUserToolName, "{}"));
        state = Apply(state, 3, new InteractionRequestEventDto(Ask("i2")));
        state = Apply(state, 4, new InteractionResolvedEventDto(Resolved("i2"), new AskUserResponseDto([new AskUserAnswerDto(["a", " b ", ""])])));

        Assert.Equal("q1", state.Runs[Run].Interactions["i2"].AnchorCallId);
        var rows = Build(state);
        var summary = Assert.IsType<InteractionSummaryRow>(rows[rows.FindIndex(r => r is ToolRow { CallId: "q1" }) + 1]);
        Assert.Equal((ResolvedOutcome.Answered, "a, b"), (summary.Outcome, summary.Detail));
    }

    [Fact]
    public void A_question_with_an_ambiguous_origin_draws_no_summary()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("q1", ConversationReducer.AskUserToolName, "{}"));
        state = Apply(state, 3, new ToolStartEventDto("q2", ConversationReducer.AskUserToolName, "{}"));
        state = Apply(state, 4, new InteractionRequestEventDto(Ask("i2")));
        state = Apply(state, 5, new InteractionResolvedEventDto(Resolved("i2"), new AskUserResponseDto(null)));

        Assert.Null(state.Runs[Run].Interactions["i2"].AnchorCallId);
        Assert.DoesNotContain(Build(state), r => r is InteractionSummaryRow);
    }

    [Fact]
    public void Aborted_interactions_read_as_ended_without_an_answer()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("c1", "Bash", "{}"));
        state = Apply(state, 3, new InteractionRequestEventDto(Permission("i1", "c1")));
        state = Apply(state, 4, new InteractionResolvedEventDto(Resolved("i1", "aborted")));

        Assert.Equal(ResolvedOutcome.Cancelled, Assert.Single(Build(state).OfType<InteractionSummaryRow>()).Outcome);
    }

    [Fact]
    public void Replays_and_a_stale_snapshot_never_erase_a_recorded_outcome()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("c1", "Bash", "{}"));
        state = Apply(state, 3, new InteractionRequestEventDto(Permission("i1", "c1")));
        state = Apply(state, 4, new InteractionResolvedEventDto(Resolved("i1"), new ToolPermissionResponseDto(PermissionChoices.AllowOnce)));

        // 重放(序号不大于已收到的)直接丢弃;就算序号更大,重复的请求也不覆盖已有结局
        state = Apply(state, 5, new InteractionRequestEventDto(Permission("i1", "c1")));
        Assert.NotNull(state.Runs[Run].Interactions["i1"].Resolution);

        // 旧快照里还没有结局:合并后结局仍在
        var snapshot = new RunSnapshotDto("r1", "s1", "w1", null, 0, "running", null, 1, null, 3, "fresh",
            [new SeqEventDto(1, new RunStartEventDto("r1", "s1", "sonnet")), new SeqEventDto(2, new ToolStartEventDto("c1", "Bash", "{}")), new SeqEventDto(3, new InteractionRequestEventDto(Permission("i1", "c1")))],
            [], [], false, false);
        state = ConversationReducer.ApplyRunSnapshot(state, Device, snapshot, 0);
        Assert.Equal(ResolvedOutcome.Allowed, Assert.Single(Build(state).OfType<InteractionSummaryRow>()).Outcome);
    }

    [Fact]
    public void An_approved_tool_stays_out_of_tool_clusters_so_its_summary_stays_visible()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("c0", "Read", "{\"file_path\":\"a.txt\"}"));
        state = Apply(state, 3, new ToolEndEventDto("c0", "x", null, false, null, null, false, 5));
        state = Apply(state, 4, new ToolStartEventDto("c3", "Read", "{\"file_path\":\"b.txt\"}"));
        state = Apply(state, 5, new ToolEndEventDto("c3", "x", null, false, null, null, false, 5));
        state = Apply(state, 6, new ToolStartEventDto("c1", "Bash", "{\"command\":\"ls\"}"));
        state = Apply(state, 7, new InteractionRequestEventDto(Permission("i1", "c1")));
        state = Apply(state, 8, new InteractionResolvedEventDto(Resolved("i1"), new ToolPermissionResponseDto(PermissionChoices.AllowOnce)));
        state = Apply(state, 9, new ToolEndEventDto("c1", "ok", null, false, null, null, false, 5));

        var rows = Build(state, groupToolRuns: true);
        // 审批过的 c1 和它的摘要都在顶层(和等待审批时一样单独成行);别的工具照常成簇,簇里不含 c1
        var groups = rows.OfType<ToolRunGroupRow>().ToList();
        Assert.All(groups, g => Assert.Equal(2, g.Tools));
        var c1 = rows.FindIndex(r => r is ToolRow { CallId: "c1" });
        Assert.IsType<InteractionSummaryRow>(rows[c1 + 1]);
        foreach (var g in groups)
        {
            var at = rows.IndexOf(g);
            Assert.DoesNotContain(rows.Skip(at + 1).Take(g.Members), r => r is ToolRow { CallId: "c1" } or InteractionSummaryRow);
        }
    }

    [Fact]
    public void A_denied_tool_suppresses_its_redundant_generic_failure_line()
    {
        var state = Started();
        state = Apply(state, 2, new ToolStartEventDto("c1", "Bash", "{\"command\":\"rm -rf tmp\"}"));
        state = Apply(state, 3, new InteractionRequestEventDto(Permission("i1", "c1")));
        state = Apply(state, 4, new InteractionResolvedEventDto(Resolved("i1"), new ToolPermissionResponseDto(PermissionChoices.Deny)));
        state = Apply(state, 5, new ToolEndEventDto("c1", "Denied by user", null, false, null, null, true, 5));

        var rows = Build(state);
        var tool = Assert.IsType<ToolRow>(rows.Single(r => r is ToolRow { CallId: "c1" }));
        Assert.True(tool.SuppressFailureLine);
        var vm = new Ncw.Client.ViewModels.ToolRowViewModel(tool, static id => id);
        Assert.True(vm.HasFailureLine);
        Assert.False(vm.HasGenericFailureLine);
    }
}
