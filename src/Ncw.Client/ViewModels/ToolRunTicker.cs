using CommunityToolkit.Mvvm.ComponentModel;
using Ncw.Client.Transcript;
using Ncw.Core.Domain;

namespace Ncw.Client.ViewModels;

/// <summary>
/// 实时 ticker 的视图合同(docs/design/03 §13.4):视口(<c>NcwWorkTicker</c>)只认它,桌面和手机共用同一份物理与透明度曲线。
/// 槽位对象是固定的 5 + 5 个,原地改内容(零分配);<see cref="Updated"/> 在每次同步后带上「上移几行」和「当前可见几行」。
/// </summary>
public interface ITickerSource
{
    int VisibleCount { get; }

    object GetLine(int index);

    object GetExit(int index);

    /// <summary>上滑落定后清掉离场的快照。</summary>
    void ClearExiting();

    event Action<int, int>? Updated;
}

/// <summary>
/// ticker 窗口里的一个固定槽位。只有结构化数据(种类、名字、目标、状态),动词之类的界面文字由界面按它拼。
/// <see cref="StepKey"/> 同一步原地更新时不变,界面据此区分「这一行在更新」和「换了一行」。
/// </summary>
public sealed partial class TickerLineViewModel : ObservableObject
{
    [ObservableProperty] public partial bool IsVisible { get; set; }

    [ObservableProperty] public partial string? StepKey { get; set; }

    [ObservableProperty] public partial ToolKind Kind { get; set; }

    [ObservableProperty] public partial string Name { get; set; } = "";

    [ObservableProperty] public partial string Target { get; set; } = "";

    [ObservableProperty] public partial ToolRowStatus Status { get; set; }

    [ObservableProperty] public partial bool IsThought { get; set; }

    [ObservableProperty] public partial int Added { get; set; }

    [ObservableProperty] public partial int Removed { get; set; }

    /// <summary>显示的目标:思考步骤原样显示摘要,文件只取文件名,命令 / 其他是第一行;没有目标时退回工具名。</summary>
    public string DisplayTarget
    {
        get
        {
            if (IsThought)
            {
                return Target;
            }

            var target = ToolRunGroupRowViewModel.TargetNameOf(Kind, Target);
            return target.Length > 0 ? target : Name;
        }
    }

    /// <summary>只有 Running 才转圈 / 扫光;Unknown(设备断开)和 Interrupted 都不算(规则 7)。</summary>
    public bool IsRunning => Status == ToolRowStatus.Running;

    public bool IsFailed => Status == ToolRowStatus.Failed;

    public bool IsDone => Status == ToolRowStatus.Done;

    public bool HasAdded => Added > 0;

    public bool HasRemoved => Removed > 0;

    public bool HasStats => HasAdded || HasRemoved;

    public string AddedText => $"+{Added}";

    public string RemovedText => $"−{Removed}";

    public void SetFrom(ToolRunStep step)
    {
        IsVisible = true;
        // 先写 StepKey 与 IsThought 再写 Target:目标文字控件靠它判断「同一步在更新」还是「换了一步」
        StepKey = step.Key;
        IsThought = step.IsThought;
        Kind = step.Kind;
        Name = step.Name;
        Target = step.Target;
        Status = step.Status;
        Added = step.Added;
        Removed = step.Removed;
    }

    public void CopyFrom(TickerLineViewModel source)
    {
        IsVisible = source.IsVisible;
        StepKey = source.StepKey;
        IsThought = source.IsThought;
        Kind = source.Kind;
        Name = source.Name;
        Target = source.Target;
        Status = source.Status;
        Added = source.Added;
        Removed = source.Removed;
    }

    public void Clear()
    {
        IsVisible = false;
        StepKey = null;
        IsThought = false;
        Added = 0;
        Removed = 0;
    }

    partial void OnKindChanged(ToolKind value) => OnPropertyChanged(nameof(DisplayTarget));

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DisplayTarget));

    partial void OnTargetChanged(string value) => OnPropertyChanged(nameof(DisplayTarget));

    partial void OnIsThoughtChanged(bool value) => OnPropertyChanged(nameof(DisplayTarget));

    partial void OnAddedChanged(int value)
    {
        OnPropertyChanged(nameof(HasAdded));
        OnPropertyChanged(nameof(HasStats));
        OnPropertyChanged(nameof(AddedText));
    }

    partial void OnRemovedChanged(int value)
    {
        OnPropertyChanged(nameof(HasRemoved));
        OnPropertyChanged(nameof(HasStats));
        OnPropertyChanged(nameof(RemovedText));
    }

    partial void OnStatusChanged(ToolRowStatus value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsDone));
    }
}

/// <summary>
/// 一串连续工具的实时 ticker 数据源:固定 5 个槽位,最新的在最后。<see cref="Sync"/> 用一份最近步骤快照原地更新槽位,
/// 并通过 <see cref="TickerShift"/>(纯函数)算出上移了几行,离场的行先拷进 <c>Exit</c> 槽位让视口做淡出。
/// 只在这一串进行中且表头收起时挂载(<see cref="ToolRunGroupRowViewModel.Ticker"/>),其余时间没有任何 ticker 视觉。
/// </summary>
public sealed class ToolRunTicker : ITickerSource
{
    private const int MaxLines = TickerShift.MaxRows;

    private readonly TickerLineViewModel[] _lines = CreateSlots();
    private readonly TickerLineViewModel[] _exits = CreateSlots();
    private string[] _previousKeys = [];
    private bool _synced;

    public int VisibleCount => _previousKeys.Length;

    public event Action<int, int>? Updated;

    public object GetLine(int index) => _lines[index];

    public object GetExit(int index) => _exits[index];

    public void ClearExiting()
    {
        foreach (var exit in _exits)
        {
            exit.Clear();
        }
    }

    /// <summary>用最近的步骤快照更新槽位。第一次同步只落位,不触发动画。</summary>
    public void Sync(ToolRunSteps steps)
    {
        var count = Math.Min(steps.Count, MaxLines);
        var skip = steps.Count - count;
        var nextKeys = new string[count];
        for (var i = 0; i < count; i++)
        {
            nextKeys[i] = steps[skip + i].Key;
        }

        var previousCount = _previousKeys.Length;
        var shift = _synced ? TickerShift.Compute(_previousKeys, nextKeys) : 0;
        if (shift > 0)
        {
            ShiftExiting(shift);
        }

        for (var i = 0; i < count; i++)
        {
            _lines[i].SetFrom(steps[skip + i]);
        }

        for (var i = count; i < MaxLines; i++)
        {
            _lines[i].Clear();
        }

        var wasSynced = _synced;
        _synced = true;
        _previousKeys = nextKeys;
        if (wasSynced && (shift > 0 || previousCount != count))
        {
            Updated?.Invoke(shift, count);
        }
    }

    /// <summary>离场的行:旧的往后挪,最上面滑出去的 <paramref name="shift"/> 行拷进最前面的离场槽位(离得最近的在最前)。</summary>
    private void ShiftExiting(int shift)
    {
        var clamped = Math.Clamp(shift, 1, MaxLines);
        for (var dst = MaxLines - 1; dst >= clamped; dst--)
        {
            _exits[dst].CopyFrom(_exits[dst - clamped]);
        }

        for (var i = 0; i < clamped; i++)
        {
            _exits[clamped - 1 - i].CopyFrom(_lines[i]);
        }
    }

    private static TickerLineViewModel[] CreateSlots()
    {
        var slots = new TickerLineViewModel[MaxLines];
        for (var i = 0; i < slots.Length; i++)
        {
            slots[i] = new TickerLineViewModel();
        }

        return slots;
    }
}
