using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ncw.Client.Actions;
using Ncw.Client.Services;
using Ncw.Client.Stores;
using Ncw.Client.Transcript;
using Ncw.Client.Widgets;
using Ncw.Core.Domain;
using Ncw.Protocol.Methods;

namespace Ncw.Client.ViewModels;

/// <summary>
/// 转录里一行的视图模型。身份是 <see cref="Key"/>:Store 变了之后 <see cref="ConversationViewModel"/> 重新派生出行,
/// 按 key 对齐到已有的这些对象上调 <see cref="Update"/>——展开 / 折叠这类纯 UI 状态留在这里,不会因为数据更新而丢。
/// </summary>
public abstract class RowViewModel(string key) : ObservableObject
{
    private int _groupDepth;

    public string Key { get; } = key;

    /// <summary>
    /// 这一行在几层展开着的分组里(「工作区」、连续工具分组;0 = 不在组里,界面按层缩进)。
    /// 位置决定,由 <see cref="ConversationViewModel"/> 在对齐行时标记,创建时就带上(容器准备时要读)。
    /// </summary>
    public int GroupDepth
    {
        get => _groupDepth;
        internal set
        {
            if (SetProperty(ref _groupDepth, value))
            {
                OnPropertyChanged(nameof(InWorkGroup));
            }
        }
    }

    /// <summary>这一行是某个展开着的分组的成员。</summary>
    public bool InWorkGroup => GroupDepth > 0;

    /// <summary>
    /// 这一行被移出转录时要不要播放退场(淡出 + 高度收拢,docs/design/03 §13.11)。纯 UI 状态,由 <see cref="ConversationViewModel"/> 在对齐行、
    /// 删掉这一行之前标记:审批 / 提问处理完、用户确认删除的那一轮 → true;切换会话、流式里行被替换或收进分组 → false(直接消失,不抖)。
    /// </summary>
    public bool LeavesWithMotion { get; internal set; }

    /// <summary>用新派生出来的行更新自己;没有变化返回 false。</summary>
    public abstract bool Update(TranscriptRow row);
}

/// <summary>带一条派生数据 <typeparamref name="T"/> 的行。数据变了就通知全部属性(派生属性很多,逐个通知不值得)。</summary>
public abstract class RowViewModel<T>(T row) : RowViewModel(row.Key) where T : TranscriptRow
{
    public T Row { get; private set; } = row;

    public sealed override bool Update(TranscriptRow row)
    {
        if (row is not T next || Equals(Row, next))
        {
            return false;
        }

        Row = next;
        OnRowUpdated();
        OnPropertyChanged(string.Empty);
        return true;
    }

    /// <summary>新的行数据已经就位、通知全部属性之前(要在通知之前把派生出来的东西同步好的行重写它)。</summary>
    protected virtual void OnRowUpdated()
    {
    }
}

public sealed partial class UserRowViewModel(UserRow row, IReadOnlyList<ImageThumbViewModel>? images = null) : RowViewModel<UserRow>(row)
{
    /// <summary>这条消息里的图片(缩略图;消息落库后不会变,所以随行创建一次)。没有引用可取时为空,界面退化成「N 张图片」。</summary>
    public IReadOnlyList<ImageThumbViewModel> Images { get; } = images ?? [];

    public bool HasThumbs => Images.Count > 0;

    /// <summary>有图片但取不到引用(比如旧快照):只显示张数。</summary>
    public bool HasImageCountOnly => Row.ImageCount > 0 && Images.Count == 0;

    /// <summary>正在编辑这条提问(纯 UI 状态:数据更新不会丢)。</summary>
    [ObservableProperty] public partial bool IsEditing { get; set; }

    /// <summary>编辑框里的文字。</summary>
    [ObservableProperty] public partial string EditText { get; set; } = "";

    /// <summary>点了「删除这一轮」、等第二次确认。</summary>
    [ObservableProperty] public partial bool IsConfirmingDelete { get; set; }

    /// <summary>长提问超过 8 行时默认折叠,展开与否是纯 UI 状态(docs/design/03 §13.2)。</summary>
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public string MessageId => Row.MessageId;

    public string Text => Row.Text;

    /// <summary>该条提示词经由开放网关提交(issue #180)。</summary>
    public bool IsFromGateway => Row.IsFromGateway;

    public string FilesText => Row.FilesText;

    public bool HasFiles => Row.FilesText.Length > 0;

    public int ImageCount => Row.ImageCount;

    public bool HasImages => Row.ImageCount > 0;

    public DateTimeOffset At => Row.At;
}

public sealed partial class AssistantRowViewModel(AssistantRow row) : RowViewModel<AssistantRow>(row)
{
    /// <summary>这是最近一轮的最后一段回复、已经写完:可以「重新生成」。由 <see cref="ConversationViewModel"/> 在每次对齐行之后标记(取决于位置,不是行自己的数据)。</summary>
    [ObservableProperty] public partial bool CanRegenerate { get; set; }

    /// <summary>这段回复之前有一条可见提问(它属于某一轮):可以「从这里分支」。位置决定,由 <see cref="ConversationViewModel"/> 在每次对齐行之后标记。</summary>
    [ObservableProperty] public partial bool HasTurn { get; set; }

    /// <summary>点了「删除回复」、等第二次确认(纯 UI 状态)。</summary>
    [ObservableProperty] public partial bool IsConfirmingDelete { get; set; }

    /// <summary>「重新生成」按钮显示:位置允许,且没在等删除确认(确认态只留确认文字和两个按钮)。</summary>
    public bool ShowRegenerate => CanRegenerate && !IsConfirmingDelete;

    /// <summary>「分支」按钮显示:属于某一轮,且没在等删除确认。</summary>
    public bool ShowBranch => HasTurn && !IsConfirmingDelete;

    partial void OnCanRegenerateChanged(bool value) => OnPropertyChanged(nameof(ShowRegenerate));

    partial void OnHasTurnChanged(bool value) => OnPropertyChanged(nameof(ShowBranch));

    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRegenerate));
        OnPropertyChanged(nameof(ShowBranch));
    }

    public string MessageId => Row.MessageId;

    public string Text => Row.Text;

    public bool IsStreaming => Row.IsStreaming;
}

/// <summary>分组表头(「工作区」、连续工具分组)共同的一面:界面点表头时只认它,不关心是哪一种。</summary>
public interface IGroupHeaderRowViewModel
{
    bool IsExpanded { get; set; }
}

/// <summary>
/// 「工作区」分组表头(<see cref="WorkGroupRow"/>):默认收起,展开与否是纯 UI 状态。展开 / 收起由 <see cref="ConversationViewModel"/> 决定成员行在不在转录里,
/// 所以 <see cref="IsExpanded"/> 变了要通知它(<paramref name="toggled"/>:表头 key、是否展开)。摘要的数字来自行,文字由界面拼。
/// </summary>
public sealed partial class WorkGroupRowViewModel(WorkGroupRow row, bool expanded, Action<string, bool> toggled) : RowViewModel<WorkGroupRow>(row), IGroupHeaderRowViewModel
{
    [ObservableProperty] public partial bool IsExpanded { get; set; } = expanded;

    public int Actions => Row.Actions;

    public int Failed => Row.Failed;

    public bool HasActions => Row.Actions > 0;

    public bool HasFailed => Row.Failed > 0;

    partial void OnIsExpandedChanged(bool value) => toggled(Key, value);
}

/// <summary>
/// 连续工具分组表头(<see cref="ToolRunGroupRow"/>,03 §6):默认收起,展开与否是纯 UI 状态(同「工作区」)。
/// 有「当前动作」时界面显示转圈 +「正在编辑 xxx · 第 N 个操作」,否则显示各类工具的个数;文字由界面按 <see cref="RowViewModel{T}.Row"/> 拼。
/// </summary>
public sealed partial class ToolRunGroupRowViewModel(ToolRunGroupRow row, bool expanded, Action<string, bool> toggled) : RowViewModel<ToolRunGroupRow>(row), IGroupHeaderRowViewModel
{
    private ToolRunTicker? _ticker;

    [ObservableProperty] public partial bool IsExpanded { get; set; } = expanded;

    /// <summary>
    /// 实时 ticker(03 §13):这一串进行中且表头收起时才有,否则是 null(界面据此卸载,空闲的一串没有任何 ticker 视觉)。
    /// 数据源跟着行更新原地同步;展开又收起时是同一个对象,视口重新挂载时直接落位。
    /// </summary>
    public ITickerSource? Ticker
    {
        get
        {
            if (!ShowsTicker)
            {
                return null;
            }

            if (_ticker is null)
            {
                _ticker = new ToolRunTicker();
                _ticker.Sync(Row.Steps);
            }

            return _ticker;
        }
    }

    /// <summary>ticker 在显示:这一串进行中且表头收起。显示时表头只写个数(当前动作由 ticker 说),不写「第 N 个操作」。</summary>
    public bool ShowsTicker => Row.Live && !IsExpanded;

    /// <summary>表头右侧的「第 N 个操作」:有当前动作、ticker 没在显示时才有。</summary>
    public bool ShowsProgress => IsActive && !ShowsTicker;

    protected override void OnRowUpdated() => _ticker?.Sync(Row.Steps);

    public int Tools => Row.Tools;

    public int Failed => Row.Failed;

    public bool HasFailed => Row.Failed > 0;

    public bool IsActive => Row.Active is not null;

    /// <summary>当前动作是第几个工具(从 1 起;没有当前动作时为 0)。</summary>
    public int ActiveIndex => Row.Active?.Index ?? 0;

    /// <summary>当前动作的目标:路径只取文件名(完整路径在展开后的工具行里),命令 / 其他是第一行。</summary>
    public string ActiveTarget => Row.Active is { } active ? TargetNameOf(active.Kind, active.Target) : "";

    public bool HasAdded => Row.Added > 0;

    public bool HasRemoved => Row.Removed > 0;

    public bool HasStats => HasAdded || HasRemoved;

    public string AddedText => $"+{Row.Added}";

    public string RemovedText => $"−{Row.Removed}";

    public static string TargetNameOf(ToolKind kind, string target)
    {
        if (kind is not (ToolKind.Read or ToolKind.Edit or ToolKind.Write))
        {
            return target;
        }

        var name = Path.GetFileName(target.TrimEnd('/', '\\'));
        return name.Length > 0 ? name : target;
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsTicker));
        OnPropertyChanged(nameof(ShowsProgress));
        OnPropertyChanged(nameof(Ticker));
        toggled(Key, value);
    }
}

/// <summary>
/// 思考块:默认折叠;展开与否是纯 UI 状态。标题三选一:流式中「思考中…」、有耗时「思考了 N 秒」、量不出耗时(旧消息 / 上游没给)只写「思考」——
/// 不显示一个假的「0 秒」。
/// </summary>
public sealed partial class ThinkingRowViewModel(ThinkingRow row) : RowViewModel<ThinkingRow>(row)
{
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public string Text => Row.Text;

    public bool IsStreaming => Row.IsStreaming;

    public bool HasDuration => Row.DurationMs is > 0;

    public int Seconds => Row.DurationMs is { } ms and > 0 ? (int)Math.Max(1, Math.Round(ms / 1000.0)) : 0;

    public bool ShowDuration => !Row.IsStreaming && HasDuration;

    public bool ShowPlainLabel => !Row.IsStreaming && !HasDuration;

    public bool CanExpand => Row.Text.Length > 0;

    /// <summary>折叠状态下正在思考时显示最后一行摘要(最多 120 字),避免十几秒等待里只有静态标签。</summary>
    public string LivePreview
    {
        get
        {
            if (!Row.IsStreaming || Row.Text.Length == 0)
            {
                return "";
            }

            var span = Row.Text.AsSpan().TrimEnd();
            if (span.IsEmpty)
            {
                return "";
            }

            var nl = span.LastIndexOf('\n');
            if (nl >= 0)
            {
                span = span[(nl + 1)..].Trim();
            }

            return span.Length <= 120 ? span.ToString() : string.Concat(span[..119], "…");
        }
    }

    public bool ShowCollapsedPreview => IsStreaming && !IsExpanded && LivePreview.Length > 0;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowCollapsedPreview));
}

/// <summary>
/// 执行环境标识(AGENTS.md §5)的显示规则,工具行和可视化卡片共用一份:文字是「设备 · 环境」(环境名为空就只写设备,不留一个悬空的「·」);
/// 行上要不要画:本机环境不画(每行都写「本机 · local」是噪音,它在悬停提示里),SSH / 未知 / 其他环境一定画。
/// </summary>
public static class EnvBadge
{
    public static string? Label(EnvRefDto? env, Func<string, string> deviceName) =>
        env is null ? null : env.Name.Length > 0 ? $"{deviceName(env.DeviceId)} · {env.Name}" : deviceName(env.DeviceId);

    public static bool ShowsOnRow(EnvRefDto? env) => env is not null && env.Type != "local";

    public static bool IsSsh(EnvRefDto? env) => env?.Type == "ssh";
}

public sealed record DiffLine(string Text, bool IsAdded, bool IsRemoved);

/// <summary>
/// 一次工具调用(转录里的一行文字)。结果一律默认不展示(包括失败的:失败只用红色标出):
/// 展开看摘要(diff 行 / 命令输出前几行)是纯 UI 状态,用户点开才看。状态、环境标识、统计来自派生行。
/// </summary>
public sealed partial class ToolRowViewModel(ToolRow row, Func<string, string> deviceName, Func<string?>? projectRoot = null, Action<string>? openFile = null,
    string? deviceId = null, IImageSource? images = null, AttachmentActions? attachments = null) : RowViewModel<ToolRow>(row)
{
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public string Name => Row.Name;

    public string Target => Row.Target;

    /// <summary>读 / 改 / 写 / 搜索的目标是路径:单行显示时文件名在前、目录在后(目录淡色、放不下就截断),一眼能认出是哪个文件。</summary>
    private bool TargetIsPath => Row.Kind is ToolKind.Read or ToolKind.Edit or ToolKind.Write && Row.Target.Contains('/', StringComparison.Ordinal);

    /// <summary>单行显示的主文字:路径是文件名,其余是目标的第一行(命令可能多行)。</summary>
    public string TargetName
    {
        get
        {
            var target = Row.Target.AsSpan().Trim();
            if (TargetIsPath)
            {
                var trimmed = target.TrimEnd('/');
                return trimmed[(trimmed.LastIndexOf('/') + 1)..].ToString();
            }

            var newline = target.IndexOf('\n');
            return (newline >= 0 ? target[..newline] : target).ToString();
        }
    }

    /// <summary>路径的目录部分(淡色);不是路径时为空。</summary>
    public string TargetDir
    {
        get
        {
            if (!TargetIsPath)
            {
                return "";
            }

            var trimmed = Row.Target.Trim().TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            return slash > 0 ? RelativeDir(trimmed[..slash], projectRoot?.Invoke()) : "";
        }
    }

    /// <summary>
    /// 项目里的目录按项目相对显示(<c>/Users/me/code/app/src/ui</c> → <c>src/ui</c>;项目根本身是空),项目外的照原样(那是该引起注意的)。
    /// 完整路径在整行的提示里(<see cref="Tip"/>)。
    /// </summary>
    public static string RelativeDir(string dir, string? root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return dir;
        }

        var r = root.TrimEnd('/');
        if (string.Equals(dir, r, StringComparison.Ordinal))
        {
            return "";
        }

        return dir.StartsWith(r + "/", StringComparison.Ordinal) ? dir[(r.Length + 1)..] : dir;
    }

    /// <summary>失败的调用:输出(stderr / 错误信息)的第一行,行下面一行红字说明为什么失败,不用点开才知道(03 §11.5)。没有输出为空。</summary>
    public string FailureLine => IsFailed && Row.Preview.Length > 0
        ? Row.Preview.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (l.Length > 1 ? l[1..] : "").Trim()).FirstOrDefault(l => l.Length > 0) ?? ""
        : "";

    public bool HasFailureLine => FailureLine.Length > 0;

    /// <summary>
    /// 目录接在文件名后面的那一段(带两个空格的间隔;不是路径为空)。文件名和目录画在同一个 TextBlock 的两个 Run 里,
    /// 整体只占剩余宽度、放不下从末尾截断——分成两个控件时文件名列按内容宽度量,长命令会溢出到右侧的状态列上。
    /// </summary>
    public string TargetDirSuffix => TargetDir is { Length: > 0 } dir ? "  " + dir : "";

    public ToolKind Kind => Row.Kind;

    public bool IsMedia => Row.MediaKind is not null;

    private bool IsVideoMedia => Row.MediaKind == GeneratedMediaKind.Video;

    public ToolRowViewModel? VideoPreview => IsVideoMedia && CanSaveMedia ? this : null;

    public bool IsMediaUnknown => Row.Status == ToolRowStatus.Unknown;

    public bool ShowsMediaActions => IsMedia && (CanViewMediaImage || CanSaveMedia || ShowsEnv);

    private bool IsAudioMedia => Row.MediaKind == GeneratedMediaKind.Audio;

    public bool HasGenericFailureLine => !IsMedia && HasFailureLine && !Row.SuppressFailureLine;

    public bool ShowsNonImageMediaStatus => (IsVideoMedia || IsAudioMedia) && !IsDone;

    public bool IsGeneratingVideo => IsVideoMedia && IsRunning && !IsQueued;

    public bool IsGeneratingAudio => IsAudioMedia && IsRunning && !IsQueued;

    public bool IsVideoGenerationFailed => IsVideoMedia && IsFailed;

    public bool IsAudioGenerationFailed => IsAudioMedia && IsFailed;

    public bool CanViewMediaImage => Row is { Status: ToolRowStatus.Done, MediaKind: GeneratedMediaKind.Image, Media: not null }
        && deviceId is not null && images is not null;

    public ToolRowViewModel? ImagePreview => Row.MediaKind == GeneratedMediaKind.Image ? this : null;

    public bool IsGeneratingImage => ImagePreview is not null && IsRunning && !IsQueued;

    public bool CanSaveMedia => attachments is not null && deviceId is not null && Row.Media is not null
        && Row.Status == ToolRowStatus.Done && MediaFileExtension is not null;

    public string? MediaFileExtension => Row.Media?.Mime.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "video/mp4" => ".mp4",
        "video/webm" => ".webm",
        "video/quicktime" => ".mov",
        "audio/mpeg" or "audio/mp3" => ".mp3",
        _ => null,
    };

    public Task<ImageBytes?> LoadMediaImageAsync(string url, CancellationToken ct) =>
        Row is { MediaKind: GeneratedMediaKind.Image, Media.Url: var current } && current == url && deviceId is not null && images is not null
            ? images.LoadAsync(deviceId, url, ct)
            : Task.FromResult<ImageBytes?>(null);

    public async Task<bool> SaveMediaAsync(Stream destination, CancellationToken ct)
    {
        if (!CanSaveMedia || attachments is null || deviceId is null || Row.Media is not { } media) return false;

        return (await attachments.DownloadAsync(deviceId, media.Url, destination, ct).ConfigureAwait(false)).IsOk;
    }

    public bool IsCommand => Row.Kind == ToolKind.Command;

    public bool IsEdit => Row.Kind is ToolKind.Edit or ToolKind.Write;

    public bool IsRead => Row.Kind == ToolKind.Read;

    public bool IsSearch => Row.Kind == ToolKind.Search;

    public bool IsOther => Row.Kind == ToolKind.Other;

    public bool IsRunning => Row.Status == ToolRowStatus.Running;

    public bool IsDone => Row.Status == ToolRowStatus.Done;

    public bool IsFailed => Row.Status == ToolRowStatus.Failed;

    public bool IsWaiting => Row.Status == ToolRowStatus.WaitingApproval;

    public bool IsInterrupted => Row.Status == ToolRowStatus.Interrupted;

    public bool IsQueued => Row.QueuedAhead is not null;

    public int QueuedAhead => Row.QueuedAhead ?? 0;

    /// <summary>「设备 · 环境」:在哪台设备的哪个环境里执行(AGENTS.md §5)。没有环境信息为 null。</summary>
    public string? EnvLabel => EnvBadge.Label(Row.Env, deviceName);

    public bool IsSsh => EnvBadge.IsSsh(Row.Env);

    /// <summary>行上要不要画「设备 · 环境」(<see cref="EnvBadge.ShowsOnRow"/>);本机环境的标识仍在整行的提示里(<see cref="Tip"/>)。</summary>
    public bool ShowsEnv => EnvBadge.ShowsOnRow(Row.Env);

    /// <summary>整行的悬停提示:完整目标 + 执行环境(设备 · 环境,本机的也有)。</summary>
    public string Tip => EnvLabel is { } env ? $"{Row.Target}\n{env}" : Row.Target;

    public bool HasPreview => Row.Preview.Length > 0;

    public bool HasMore => Row.MoreLines > 0;

    public int MoreLines => Row.MoreLines;

    public bool HasStats => Row.Added > 0 || Row.Removed > 0;

    public bool HasAdded => Row.Added > 0;

    public bool HasRemoved => Row.Removed > 0;

    public string AddedText => $"+{Row.Added}";

    public string RemovedText => $"−{Row.Removed}";

    public IReadOnlyList<DiffLine> PreviewLines =>
        [.. Row.Preview.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => new DiffLine(l.Length > 1 ? l[1..] : "", l[0] == '+', l[0] == '-'))];

    /// <summary>可展开 = 有摘要可看。</summary>
    public bool CanExpand => HasPreview;

    /// <summary>供步骤行悬停快拷与展开态复制按钮使用的纯文本输出(命令带上命令行,其余取预览或目标)。</summary>
    public string CopyableOutput
    {
        get
        {
            if (IsMedia)
            {
                return "";
            }

            if (Row.Preview.Length > 0)
            {
                var lines = Row.Preview.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(static l => l.Length > 0 && l[0] is '+' or '-' ? l : l.Length > 1 ? l[1..] : "");
                var body = string.Join('\n', lines);
                return IsCommand && Row.Target.Length > 0 ? $"$ {Row.Target}\n{body}" : body;
            }

            return Row.Target;
        }
    }

    public bool HasCopyableOutput => !IsMedia && CopyableOutput.Length > 0;

    /// <summary>如果是当前项目内的文件(Read / Edit / Write),返回项目相对路径,供快捷在工作区标签页打开。</summary>
    public string? RelativePath
    {
        get
        {
            if (!TargetIsPath || projectRoot?.Invoke() is not { Length: > 0 } root)
            {
                return null;
            }

            var path = Row.Target.Trim().TrimEnd('/');
            var r = root.TrimEnd('/');
            return path.StartsWith(r + "/", StringComparison.Ordinal) ? path[(r.Length + 1)..] : null;
        }
    }

    public bool CanOpenFile => openFile is not null && RelativePath is not null;

    [RelayCommand]
    private void OpenFile()
    {
        if (RelativePath is { } path)
        {
            openFile?.Invoke(path);
        }
    }
}

/// <summary>子代理卡片(转录里的那一张)。停止 / 转后台 / 点开是 <see cref="SubagentActions"/> 的意图,命令由 <see cref="ConversationViewModel"/> 接上。</summary>
public sealed class SubagentRowViewModel(SubagentRow row, IRelayCommand<SubagentRef> stop, IRelayCommand<SubagentRef> openIt) : RowViewModel<SubagentRow>(row)
{
    public SubagentViewState View => Row.View;

    public string Title => Row.View.AgentType.Length > 0 ? Row.View.AgentType : "Task";

    public string Description => Row.View.Description;

    public string ElapsedText => SubagentView.FormatElapsed(Row.View.Elapsed);

    public bool IsActive => Row.View.IsActive && !Row.Unknown;

    public bool IsUnknown => Row.Unknown;

    public bool IsTerminal => Row.View.IsTerminal;

    public bool IsError => Row.View.Status == SubagentStatus.Error;

    public bool IsAborted => Row.View.Status == SubagentStatus.Aborted;

    public bool IsDone => Row.View.Status == SubagentStatus.Done;

    public bool IsQueued => Row.View.Status == SubagentStatus.Queued;

    public bool CanStop => Row.View.CanStop && !Row.Unknown;

    public bool CanOpen => Row.View.CanOpen;

    public bool HasSummary => !string.IsNullOrWhiteSpace(Row.Summary);

    public string? Summary => Row.Summary;

    public bool IsBackground => Row.View.Background;

    public SubagentRef Ref => Row.Ref;

    public IRelayCommand<SubagentRef> StopCommand { get; } = stop;

    public IRelayCommand<SubagentRef> OpenCommand { get; } = openIt;
}

public sealed class ReportRowViewModel(SubagentReportRow row) : RowViewModel<SubagentReportRow>(row)
{
    public string? Summary => Row.Summary;

    public bool HasSummary => !string.IsNullOrWhiteSpace(Row.Summary);
}

public sealed class LoadEarlierRowViewModel(LoadEarlierRow row, IAsyncRelayCommand load) : RowViewModel<LoadEarlierRow>(row)
{
    public bool IsLoading => Row.IsLoading;

    public IAsyncRelayCommand LoadCommand { get; } = load;
}

public sealed partial class CompactRowViewModel(CompactRow row) : RowViewModel<CompactRow>(row)
{
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public string Summary => Row.Summary;

    public bool IsAuto => Row.Trigger != "manual";

    public int PreTokens => Row.PreTokens;

    public int PostTokens => Row.PostTokens;

    public string PreText => ComposerLogic.WindowText(Row.PreTokens);

    public string PostText => ComposerLogic.WindowText(Row.PostTokens);
}

/// <summary>
/// 一张错误卡片(docs/design/03 §11.4):一句当前语言的说明(界面按 <see cref="Code"/> / <see cref="MessageKey"/> 翻译,设备给的英文原文不直接给人看)、
/// 能做的事(重试;凭据 / 供应商类的问题直接去「模型与供应商」设置),原文收在「详情」里(可选中复制,报问题时用)。
/// </summary>
public sealed partial class ErrorRowViewModel(ErrorRow row, IAsyncRelayCommand retry, IRelayCommand? openProviders = null) : RowViewModel<ErrorRow>(row)
{
    public string Code => Row.Code;

    public string Message => Row.Message;

    public string? MessageKey => Row.MessageKey;

    public bool CanRetry => Row.CanRetry && Row.Retryable;

    public IAsyncRelayCommand RetryCommand { get; } = retry;

    /// <summary>凭据无效、别名下没有可用的供应商、供应商不支持缓存:问题在供应商配置,给一个直达设置的按钮。</summary>
    public bool CanOpenProviders => OpenProvidersCommand is not null && Row.Code is "auth" or "no_healthy_provider" or "cache_unsupported";

    public IRelayCommand? OpenProvidersCommand { get; } = openProviders;

    /// <summary>「详情」里的原文:错误码 + 上游 HTTP 状态码 + 设备给的诊断串。</summary>
    public string Detail
    {
        get
        {
            var head = Row.Status is { } status ? $"{Row.Code} · HTTP {status.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : Row.Code;
            return Row.Message.Length > 0 ? $"{head} · {Row.Message}" : head;
        }
    }

    /// <summary>展开「详情」(纯 UI 状态)。</summary>
    [ObservableProperty] public partial bool IsDetailOpen { get; set; }

    [RelayCommand]
    private void ToggleDetail() => IsDetailOpen = !IsDetailOpen;
}

public sealed class GoalStatusRowViewModel(GoalStatusRow row) : RowViewModel<GoalStatusRow>(row)
{
    public string Condition => Row.Condition;

    public string? Reason => Row.Reason;

    public bool HasReason => !string.IsNullOrWhiteSpace(Row.Reason);

    public bool IsMet => Row.Met;

    public bool IsFailed => Row.Failed;

    public bool IsCleared => Row.Cleared;

    public bool IsSet => Row.Set;

    /// <summary>既不是达成、失败、清除、设定:一次「未达成」的判定。</summary>
    public bool IsNotMet => !Row.Met && !Row.Failed && !Row.Cleared && !Row.Set;
}

/// <summary>处理完的交互留下的摘要行(docs/design/03 §13.12)。文字由界面按 <see cref="Outcome"/> 选;<see cref="Detail"/> 是答案 / 理由 / 反馈(用户自己的内容)。</summary>
public sealed class InteractionSummaryRowViewModel(InteractionSummaryRow row) : RowViewModel<InteractionSummaryRow>(row)
{
    public ResolvedOutcome Outcome => Row.Outcome;

    /// <summary>「始终允许」记住的作用域(<c>session</c> / <c>project</c> / <c>global</c>)。</summary>
    public string? Scope => Row.Scope;

    public string? Detail => Row.Detail;

    public bool HasDetail => Row.Detail is not null;

    /// <summary>放行类结局(允许 / 回答 / 批准):绿色勾。</summary>
    public bool IsPositive => Row.Outcome is ResolvedOutcome.Allowed or ResolvedOutcome.AllowedAlways or ResolvedOutcome.AllowedEdited
        or ResolvedOutcome.Answered or ResolvedOutcome.Approved or ResolvedOutcome.ApprovedNewSession;

    /// <summary>拒绝类结局:红色叉。</summary>
    public bool IsNegative => Row.Outcome is ResolvedOutcome.Denied or ResolvedOutcome.Rejected;

    /// <summary>其余(关掉、要求修改、没人回答就结束):中性图标。</summary>
    public bool IsNeutral => !IsPositive && !IsNegative;
}

public sealed class StatusRowViewModel(StatusRow row) : RowViewModel<StatusRow>(row)
{
    public RunStatusKind Kind => Row.Kind;

    public bool IsRetrying => Row.Kind == RunStatusKind.Retrying;

    public bool IsCompacting => Row.Kind == RunStatusKind.Compacting;

    public bool IsUnknown => Row.Kind == RunStatusKind.Unknown;

    public bool IsGenerating => Row.Kind == RunStatusKind.Generating;

    public int Attempt => Row.Attempt;

    public int DelaySeconds => Row.DelayMs > 0 ? (int)Math.Max(1, Math.Ceiling(Row.DelayMs / 1000.0)) : 0;

    public bool HasDelay => IsRetrying && DelaySeconds > 0;

    public bool HasNoDelay => IsRetrying && DelaySeconds <= 0;
}

/// <summary>输入框上方的待办清单。数据来自 SessionView.Todo(Core 的 <see cref="Todos"/> 从转录派生)。</summary>
public sealed partial class TodoPanelViewModel(TodoView view) : ObservableObject
{
    public TodoView View { get; } = view;

    /// <summary>展开成完整列表。默认收起:托盘里一行(正在做的那一项 + 进度)就够看,要看全部再点开(03 §14.2)。</summary>
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public IReadOnlyList<TodoRowView> Items { get; } = [.. view.Items.Select(i => new TodoRowView(i.Content, i.ActiveForm, i.Status))];

    public int Completed => View.Completed;

    public int Total => View.Total;

    public string? Current => View.Current?.ActiveForm;

    public bool IsComplete => View.IsComplete;
}

public sealed record TodoRowView(string Content, string ActiveForm, TodoStatus Status)
{
    public bool IsDone => Status == TodoStatus.Completed;

    public bool IsActive => Status == TodoStatus.InProgress;

    public bool IsPending => Status == TodoStatus.Pending;

    /// <summary>进行中显示「正在……」,其余显示内容。</summary>
    public string Text => Status == TodoStatus.InProgress && ActiveForm.Length > 0 ? ActiveForm : Content;
}

/// <summary>输入框上方的目标条。</summary>
public sealed partial class GoalBarViewModel(ActiveGoal goal, bool unknown, IAsyncRelayCommand clear) : ObservableObject
{
    /// <summary>展开成完整条件、上一次的理由和「清除目标」;默认一行(03 §14.2)。</summary>
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public string Condition => goal.Condition;

    public int Iterations => goal.Iterations;

    public bool HasIterations => goal.Iterations > 0;

    public string? LastReason => goal.LastReason;

    public bool HasLastReason => !string.IsNullOrWhiteSpace(goal.LastReason);

    public bool IsDeferred => goal.DeferredSince is not null;

    public bool IsUnknown => unknown;

    public long Tokens => goal.Tokens;

    public IAsyncRelayCommand ClearCommand { get; } = clear;
}

/// <summary>
/// 内联可视化卡片的视图模型。阶段、卡片、快照文字都来自派生行(<see cref="WidgetRow"/>,阶段由 Core 的 <see cref="WidgetView"/> 派生);
/// 状态镜像(小组件状态、提交进度)在 <c>ClientStores.Widgets</c> 里——视图把这一行贴到屏幕上(<see cref="Attach"/>)期间才订阅它,离开屏幕(虚拟化回收)就退订,所以不会每行常驻一个订阅。
/// 本类持有的纯 UI 状态:没有(展开 / 折叠在视图里)。
/// </summary>
public sealed class WidgetRowViewModel(WidgetRow row, Func<SessionRef> session, WidgetHostContext? host, Func<string, string> deviceName) : RowViewModel<WidgetRow>(row)
{
    private int _attached;

    public SessionRef Session => session();

    public WidgetRef Ref => new(Session.DeviceId, Session.SessionId, Row.CallId);

    public WidgetCard? Card => Row.Card;

    public string Title => Row.Title;

    public string ToolName => Row.ToolName;

    public WidgetPhase Phase => Row.Phase;

    public bool IsLoading => Row.Phase == WidgetPhase.Loading;

    public bool IsReady => Row.Phase is WidgetPhase.Ready or WidgetPhase.Expired;

    public bool IsExpired => Row.Phase == WidgetPhase.Expired;

    public bool IsFailed => Row.Phase == WidgetPhase.Failed;

    public bool IsUnknown => Row.Phase == WidgetPhase.Unknown;

    public bool HasCard => Row.Card is not null;

    /// <summary>还没有卡片就过期(调用没有回执而 Run 已经不在了):画占位;有卡片时过期只是个标记,内容照常显示。</summary>
    public bool ShowExpiredPlaceholder => IsExpired && !HasCard;

    /// <summary>设备断开而卡片还没出来:画「状态未知」占位。已经有卡片时内容照常显示,只在卡片头上标记。</summary>
    public bool ShowUnknownPlaceholder => IsUnknown && !HasCard;

    /// <summary>有卡片而设备断开且状态靠设备推进(等提交):卡片头上的「状态未知」标记。</summary>
    public bool ShowUnknownBadge => IsUnknown && HasCard;

    /// <summary>有卡片、没到未知、但设备断开了:桥不能调设备(「离线」标记)。</summary>
    public bool ShowOfflineBadge => IsOffline && HasCard && !IsUnknown;

    public bool ShowExpiredBadge => IsExpired && HasCard;

    /// <summary>设备断开(无论卡片是定稿的还是还在等):桥不能调设备,界面标「离线」。</summary>
    public bool IsOffline => Row.Facts.DeviceUnknown;

    public bool Interactive => Row.Facts.Interactive;

    public bool CanSubmit => WidgetView.CanSubmit(Row.Facts);

    public string LoadingText => Row.LoadingText;

    public string? DataJson => Row.DataJson;

    /// <summary>「设备 · 环境」:在哪台设备的哪个环境里生成的(AGENTS.md §5)。</summary>
    public string? EnvLabel => EnvBadge.Label(Row.Env, deviceName);

    public bool IsSsh => EnvBadge.IsSsh(Row.Env);

    /// <summary>卡片头上要不要画环境标识:和工具行同一条规则(本机不画,别的环境一定画)。</summary>
    public bool ShowsEnv => EnvBadge.ShowsOnRow(Row.Env);

    /// <summary>手机端 / WebView 不可用时的降级内容:从静态快照抽出来的文字。</summary>
    public string SnapshotText => WidgetSnapshotText.Extract(Row.Card?.Snapshot);

    public bool HasSnapshotText => SnapshotText.Length > 0;

    /// <summary>消毒拿掉过东西(界面提示一下)。</summary>
    public bool HasFindings => Row.Card is { Findings.Length: > 0 };

    public int FindingCount => Row.Card?.Findings.Sum(f => f.Count) ?? 0;

    /// <summary>有宿主能力(桌面装配了桥);否则只读(单测 / 没接设备)。</summary>
    public bool HasHost => host is not null;

    /// <summary>镜像里这张卡的状态(没读过 = <c>Loaded</c> 为假)。</summary>
    public WidgetEntry Entry => host?.Stores.Widgets.State.Of(Ref) ?? WidgetEntry.Empty;

    public event Action? EntryChanged;

    /// <summary>视图把卡贴到屏幕上:订阅镜像,并在需要时读一次状态(没读过、陈旧了、设备在线)。</summary>
    public void Attach()
    {
        if (host is null || Interlocked.Increment(ref _attached) != 1)
        {
            return;
        }

        host.Stores.Widgets.Changed += OnMirror;
        _ = LoadStateIfNeededAsync();
    }

    public void Detach()
    {
        if (host is null || Interlocked.Decrement(ref _attached) != 0)
        {
            return;
        }

        host.Stores.Widgets.Changed -= OnMirror;
    }

    /// <summary>设备重新在线 / 卡片刚就绪时,状态没读过或陈旧就重读(只在有卡片、设备在线时)。</summary>
    public Task LoadStateIfNeededAsync()
    {
        if (host is null || Row.Card is null || Row.Facts.DeviceUnknown)
        {
            return Task.CompletedTask;
        }

        var entry = Entry;
        return entry.Loaded && !entry.Stale ? Task.CompletedTask : host.Actions.GetStateAsync(Session.DeviceId, Session.SessionId, Row.CallId);
    }

    /// <summary>为视图里的 WebView 造桥(<paramref name="post"/>:把消息 JSON 送进页面)。没有宿主返回 null。</summary>
    public WidgetBridge? CreateBridge(Action<string> post) =>
        host?.CreateBridge(Ref, () => new WidgetBridgeContext(Row.Facts with { Submitted = Row.Facts.Submitted || Entry.Submit == WidgetSubmit.Accepted, AwaitingSubmit = Row.Facts.AwaitingSubmit && Entry.Submit != WidgetSubmit.Closed }, Row.Card?.Actions ?? []), post);

    /// <summary>这一刻要推给页面的环境(状态来自镜像,数据来自转录里按标题认领的最新一份)。</summary>
    public WidgetEnvironment Environment()
    {
        var entry = Entry;
        return new WidgetEnvironment(Row.Title, entry.StateJson, Row.DataJson, Row.Facts.Interactive, Row.Facts.Submitted || entry.Submit == WidgetSubmit.Accepted, Row.Card?.Actions ?? []);
    }

    private void OnMirror() => EntryChanged?.Invoke();
}
