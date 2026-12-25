using Ncw.Client.Stores;
using Ncw.Client.Widgets;
using Ncw.Core.Domain;
using Ncw.Protocol.Methods;

namespace Ncw.Client.Transcript;

/// <summary>
/// 对话转录里的一行(纯数据,由 <see cref="TranscriptBuilder"/> 从 Store 里的会话、Run、子代理、交互派生,不持有任何事实)。
/// <see cref="Key"/> 在同一份转录里稳定:同一行流式中和落库后是同一个 key,视图据此原地更新而不是重建(保住展开 / 折叠这类纯 UI 状态)。
/// 记录是值相等的(只含字符串、数字、其他记录),所以「没变」可以用 Equals 判定。不含任何界面文字。
/// </summary>
public abstract record TranscriptRow(string Key);

/// <summary>用户消息。<see cref="FilesText"/> 是引用的文件名(逗号分隔);图片只给个数;<see cref="IsFromGateway"/> 标记是否经由开放网关提交(issue #180)。</summary>
public sealed record UserRow(string Key, string MessageId, string Text, string FilesText, int ImageCount, DateTimeOffset At, bool IsFromGateway = false) : TranscriptRow(Key);

/// <summary>助手的一段文字(Markdown)。<see cref="IsStreaming"/> = 还在流,文字是到目前为止的增量。</summary>
public sealed record AssistantRow(string Key, string MessageId, string Text, bool IsStreaming) : TranscriptRow(Key);

/// <summary>思考块(默认折叠)。<see cref="DurationMs"/> 只有落库后才有。</summary>
public sealed record ThinkingRow(string Key, string Text, long? DurationMs, bool IsStreaming) : TranscriptRow(Key);

public enum ToolKind
{
    Other,
    Read,
    Edit,
    Write,
    Command,
    Search,
}

/// <summary>工具卡片的状态。<see cref="WaitingApproval"/>:有一条挂起的审批指向这次调用;<see cref="Interrupted"/>:调用没有回执而 Run 已经不在了。</summary>
public enum ToolRowStatus
{
    Running,
    Done,
    Failed,
    WaitingApproval,
    Interrupted,
    Unknown,
}

/// <summary>
/// 一次工具调用。<see cref="Env"/> 说清在哪台设备的哪个环境里执行(AGENTS.md §5):实时事件带的优先,落库的旧调用用项目所在环境兜底。
/// <see cref="Preview"/> 是摘要:Edit / Write 是 <c>+</c> / <c>-</c> 开头的 diff 行,命令是输出的前几行(每行一个前导空格);<see cref="MoreLines"/> 是没显示的行数。
/// </summary>
public sealed record ToolRow(
    string Key,
    string CallId,
    string Name,
    ToolKind Kind,
    string Target,
    ToolRowStatus Status,
    EnvRefDto? Env,
    string Preview,
    int MoreLines,
    int Added,
    int Removed,
    bool Truncated,
    int? QueuedAhead,
    GeneratedMediaKind? MediaKind = null,
    GeneratedMedia? Media = null,
    bool SuppressFailureLine = false) : TranscriptRow(Key);

/// <summary>子代理卡片(<c>Task</c> 调用)。状态文案、计时、能否停止都来自 Core 的 <see cref="SubagentView"/>,这里只带结果。</summary>
public sealed record SubagentRow(string Key, SubagentRef Ref, SubagentViewState View, string? Summary, string? Color, bool Unknown) : TranscriptRow(Key);

/// <summary>对话内 Agent 动态工作流卡片(<c>RunWorkflow</c> 调用):不被折叠进工作区分组,直接用 <c>TKCode.Arc.Workflow</c> 渲染。</summary>
public sealed record WorkflowRow(
    string Key,
    string CallId,
    string? RunId,
    string Title,
    WorkflowDefinition? FallbackDefinition,
    ToolRowStatus Status,
    EnvRefDto? Env) : TranscriptRow(Key);

/// <summary>汇报行:后台子代理的结果回传到了主代理。</summary>
public sealed record SubagentReportRow(string Key, string CallId, string ChildRunId, string? Summary) : TranscriptRow(Key);

/// <summary>转录顶部的「加载更早的消息」分页行(仅在会话还有更早历史时出现)。</summary>
public sealed record LoadEarlierRow(string Key, bool IsLoading) : TranscriptRow(Key);

/// <summary>压缩边界。</summary>
public sealed record CompactRow(string Key, string Trigger, int PreTokens, int PostTokens, string Summary) : TranscriptRow(Key);

/// <summary>错误。<see cref="MessageKey"/> 由界面翻译(没有就显示 <see cref="Message"/> 的英文诊断);<see cref="CanRetry"/> 只有最后一条错误可以重试。
/// <see cref="Status"/> 是上游的 HTTP 状态码(有就放进「详情」,便于判断是哪一类失败)。</summary>
public sealed record ErrorRow(string Key, string Code, string Message, string? MessageKey, bool Retryable, bool CanRetry, int? Status = null) : TranscriptRow(Key);

/// <summary>目标状态(达成 / 未达成 / 已设定 / 已清除)。</summary>
public sealed record GoalStatusRow(string Key, bool Met, string Condition, string? Reason, bool Failed, bool Cleared, bool Set) : TranscriptRow(Key);

public enum RunStatusKind
{
    Retrying,
    Compacting,
    Unknown,
    Generating,
}

/// <summary>转录末尾的运行状态提示:上游重试中、正在压缩、设备断开(状态未知)、等待模型生成首字 / 下一轮。</summary>
public sealed record StatusRow(string Key, RunStatusKind Kind, int Attempt, int DelayMs) : TranscriptRow(Key);

/// <summary>一条挂起的交互(审批、提问、计划批准、目标提案……)。<see cref="Interaction"/> 是 Store 里的那一份,不拷贝。</summary>
public sealed record InteractionRow(string Key, InteractionDto Interaction) : TranscriptRow(Key);

/// <summary>交互是怎么结束的(界面据此选文字和图标;Client 不产出界面文字)。</summary>
public enum ResolvedOutcome
{
    /// <summary>工具审批:允许本次。</summary>
    Allowed,

    /// <summary>工具审批:始终允许(<see cref="InteractionSummaryRow.Scope"/> 是记住的作用域)。</summary>
    AllowedAlways,

    /// <summary>工具审批:改了参数后允许。</summary>
    AllowedEdited,

    /// <summary>工具审批:拒绝(<see cref="InteractionSummaryRow.Detail"/> 是理由,可能没有)。</summary>
    Denied,

    /// <summary>提问:回答了(<see cref="InteractionSummaryRow.Detail"/> 是答案)。</summary>
    Answered,

    /// <summary>提问:关掉了,没回答。</summary>
    Dismissed,

    /// <summary>计划 / 工作流:批准(计划在当前会话执行、工作流开始运行)。</summary>
    Approved,

    /// <summary>计划:批准并在新会话里执行。</summary>
    ApprovedNewSession,

    /// <summary>计划 / 工作流:要求修改(<see cref="InteractionSummaryRow.Detail"/> 是反馈)。</summary>
    RevisionRequested,

    /// <summary>计划 / 工作流:拒绝 / 取消。</summary>
    Rejected,

    /// <summary>没人回答就结束了(中止、Run 结束)。</summary>
    Cancelled,
}

/// <summary>
/// 处理完的审批 / 提问 / 计划批准 / 工作流审批留下的一行摘要(docs/design/03 §13.12,对齐 Octopus 卡片解决后的摘要)。
/// 紧跟在发起它的工具调用行后面;数据来自 Run 镜像里折好的 <c>interaction_resolved</c>(<see cref="Ncw.Client.Stores.RunInteraction"/>)。
/// 只在 Run 镜像还在时有(本次运行的应用里见过这次交互);重启后历史里只剩工具结果本身。
/// </summary>
public sealed record InteractionSummaryRow(string Key, string InteractionId, ResolvedOutcome Outcome, string? Scope, string? Detail) : TranscriptRow(Key);

/// <summary>
/// 内联可视化卡片(<c>visualize_show_widget</c> / <c>visualize_edit_widget</c> 的一次调用)。<see cref="Phase"/> 由 Core 的 <see cref="WidgetView"/> 这一个函数从 <see cref="Facts"/> 派生
/// (桌面卡片、手机快照卡共用,不各判一遍)。<see cref="Card"/> 是引用相等的(同一份 Details 只解析一次);<see cref="DataJson"/> 是这张卡按标题认领的最新一份 <c>visualize_update_widget</c> 数据。
/// 卡片里有「设备 + 环境」标识(AGENTS.md §5):实时事件带的优先,卡片自带的次之,项目环境兜底。
/// </summary>
public sealed record WidgetRow(
    string Key,
    string CallId,
    string ToolName,
    string Title,
    WidgetCard? Card,
    WidgetPhase Phase,
    WidgetFacts Facts,
    string LoadingText,
    string? DataJson,
    EnvRefDto? Env) : TranscriptRow(Key);

/// <summary>
/// 「工作区」分组表头:一轮已经全部完成(没有运行中的 Run、没有待处理的交互、没有还在跑的工具 / 子代理)之后,这一轮里除<b>最后一段回复文字</b>以外的操作
/// (思考、工具调用、子代理、子代理汇报、中间的文字)收成一组(参考 Codex 的「已处理」折叠)。
/// 转录仍然是平铺的:表头后面紧跟 <see cref="Members"/> 行就是这一组的成员,是否展开是纯 UI 状态(<c>ConversationViewModel</c>),收起时成员行不创建视图模型。
/// <see cref="Actions"/> 是成员里的工具调用 + 子代理个数,<see cref="Failed"/> 是其中失败的工具个数;界面据此拼摘要(Client 不产出界面文字)。
/// </summary>
public sealed record WorkGroupRow(string Key, int Members, int Actions, int Failed) : GroupHeaderRow(Key, Members);

/// <summary>
/// 分组表头:转录仍然是平铺的,表头后面紧跟的 <see cref="Members"/> 行就是这一组的成员(含嵌套的内层表头和它们的成员)。
/// 是否展开是纯 UI 状态(<c>ConversationViewModel</c> 按 key 记),收起时成员行不创建视图模型。
/// </summary>
public abstract record GroupHeaderRow(string Key, int Members) : TranscriptRow(Key);

/// <summary>组里正在跑的那个工具(表头的「正在编辑 xxx · 第 N 个操作」)。<see cref="Index"/> 是它在组里的工具序号(从 1 起)。</summary>
public sealed record ToolRunActivity(ToolKind Kind, string Name, string Target, int Index);

/// <summary>
/// 工作簇 / 连续工具分组里的一步(实时 ticker 的一行,docs/design/03 §13.3 / §13.8)。<see cref="Key"/> 就是对应行的 key,所以滑动用 key 比较;
/// <see cref="IsThought"/> 为真表示思考步骤(正文摘要走流式尾巴展开,不按路径截文件名);
/// <see cref="Status"/> 只会是 Running / Done / Failed / Interrupted / Unknown(等待审批的工具不进组,见 <c>IsToolRunMember</c>);
/// 设备断开时运行中的步骤是 Unknown(规则 7:不转圈、不扫光)。<see cref="Index"/> 是它在组里的工具序号(从 1 起,思考步骤为 0)。
/// </summary>
public sealed record ToolRunStep(
    string Key,
    string Name,
    ToolKind Kind,
    string Target,
    ToolRowStatus Status,
    int Index,
    bool IsThought = false,
    int Added = 0,
    int Removed = 0);

/// <summary>
/// 一串工具里最近的几步(最多 <see cref="Ncw.Core.Domain.TickerShift.MaxRows"/> 个,按出现顺序,最新的在最后)。
/// 行记录靠值相等判定「没变」(<see cref="TranscriptRow"/>),数组是引用相等,所以包一层按元素比较。
/// </summary>
public sealed class ToolRunSteps : IReadOnlyList<ToolRunStep>, IEquatable<ToolRunSteps>
{
    public static readonly ToolRunSteps Empty = new([]);

    private readonly ToolRunStep[] _steps;

    public ToolRunSteps(IEnumerable<ToolRunStep> steps) => _steps = [.. steps];

    public int Count => _steps.Length;

    public ToolRunStep this[int index] => _steps[index];

    public IEnumerator<ToolRunStep> GetEnumerator() => ((IEnumerable<ToolRunStep>)_steps).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _steps.GetEnumerator();

    public bool Equals(ToolRunSteps? other) => other is not null && _steps.AsSpan().SequenceEqual(other._steps);

    public override bool Equals(object? obj) => Equals(obj as ToolRunSteps);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var step in _steps)
        {
            hash.Add(step);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// 工作簇 / 连续工具分组表头(03 §6 / §13.8):两段正文之间连续的思考与工具调用(≥ 2 个工具,或思考块配 ≥ 1 个工具)收成一行,运行中也收。
/// 只带数,界面据此拼摘要(Client 不产出界面文字):思考块个数、各类工具个数、失败个数、增删行合计;组里有正在跑的工具且设备没断开时带 <see cref="Active"/>。
/// key 取第一个工具行的 key,一串变长、从流式到落库都不变。
/// </summary>
public sealed record ToolRunGroupRow(
    string Key,
    int Members,
    int Tools,
    int Reads,
    int Edits,
    int Commands,
    int Searches,
    int Others,
    int Failed,
    int Added,
    int Removed,
    ToolRunActivity? Active,
    ToolRunSteps? Recent = null,
    bool Live = false,
    int Thoughts = 0) : GroupHeaderRow(Key, Members)
{
    /// <summary>
    /// 最近几步(实时 ticker 用)。没有时是空的,不是 null。<see cref="Live"/> = 这一串还在进行:有 Run 在跑、设备没断开,
    /// 而且后面只剩思考块(一旦后面出现文字或别的行,这一串就封口了)。ticker 只在进行中且表头收起时显示。
    /// </summary>
    public ToolRunSteps Steps => Recent ?? ToolRunSteps.Empty;
}
