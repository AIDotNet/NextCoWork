using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ncw.Client.Stores;
using Ncw.Core.Domain;

namespace Ncw.Client.ViewModels;

/// <summary>挂在输入框上方的选区引用卡片(参考 Octopus <c>ComposerQuoteViewModel</c>,docs/design/03 §13.8)。</summary>
public sealed class ComposerQuoteItem
{
    public ComposerQuoteItem(string text, Action<ComposerQuoteItem> onRemove)
    {
        Text = text;
        Preview = BuildPreview(text, 240);
        Tooltip = text.Length > 800 ? string.Concat(text.AsSpan(0, 800), "…") : text;
        RemoveCommand = new RelayCommand(() => onRemove(this));
    }

    /// <summary>用户选中的原始文字。</summary>
    public string Text { get; }

    /// <summary>卡片上展示的压缩预览(最多两行)。</summary>
    public string Preview { get; }

    public string Tooltip { get; }

    public IRelayCommand RemoveCommand { get; }

    private static string BuildPreview(string text, int maxChars)
    {
        var sb = new StringBuilder(Math.Min(text.Length, maxChars + 1));
        var lastSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }

            if (sb.Length >= maxChars)
            {
                sb.Append('…');
                break;
            }
        }

        return sb.ToString();
    }
}

public sealed partial class ComposerViewModel
{
    private static readonly HashSet<string> PinnedModelKeys = new(StringComparer.Ordinal);

    private readonly Dictionary<SessionRef, List<ComposerQuoteItem>> _quotesBySession = [];
    private IReadOnlyList<string> _history = [];
    private int _historyIndex = -1;
    private string _savedDraftBeforeHistory = "";
    private bool _applyingHistory;

    /// <summary>挂在输入区上方的引用卡片(按会话各记一份,发送后清空)。</summary>
    public ObservableCollection<ComposerQuoteItem> Quotes { get; } = [];

    public bool HasQuotes => Quotes.Count > 0;

    /// <summary>收到新的选区引用:界面据此聚焦输入框。</summary>
    public event Action? QuoteAdded;

    /// <summary>收藏 / 置顶模型集合变化:模型弹层据此刷新快选胶囊与星标。</summary>
    public event Action? PinnedModelsChanged;

    /// <summary>排队托盘是否展开(纯 UI 状态,默认展开)。</summary>
    [ObservableProperty] public partial bool IsQueueExpanded { get; set; } = true;

    public int QueueCount => Queue.Count;

    public string FirstQueuedPreview => Queue.Count > 0 ? Queue[0].Text : "";

    public bool ShowCollapsedQueuePreview => HasQueue && !IsQueueExpanded && FirstQueuedPreview.Length > 0;

    partial void OnIsQueueExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowCollapsedQueuePreview));

    [RelayCommand]
    private void ToggleQueueExpanded() => IsQueueExpanded = !IsQueueExpanded;

    [RelayCommand]
    private async Task ClearQueueAsync()
    {
        if (_session is not { } session || Queue.Count == 0)
        {
            return;
        }

        var items = Queue.ToList();
        foreach (var item in items)
        {
            await _commands.RemoveQueuedAsync(session, item.Id);
        }
    }

    /// <summary>当前模型是否支持调节思考强度(只有「关」一档时为假)。</summary>
    public bool CanThink => ThinkingChoices.Count > 1;

    /// <summary>当前思考档位在 <see cref="ThinkingChoices"/> 里的序号(双向绑定给 <c>NcwSteppedSlider</c>)。</summary>
    public int ThinkingIndex
    {
        get
        {
            var index = ThinkingChoices.IndexOf(Thinking);
            return index >= 0 ? index : 0;
        }
        set
        {
            if (value >= 0 && value < ThinkingChoices.Count && ThinkingChoices[value] != Thinking)
            {
                SetThinking(ThinkingChoices[value]);
            }
        }
    }

    /// <summary>合并胶囊右侧 4 格信号条点亮格数(0–4)。</summary>
    public int ThinkingBarCount => Thinking switch
    {
        "off" => 0,
        "minimal" or "low" => 1,
        "auto" or "medium" => 2,
        "high" => 3,
        "max" or "xhigh" => 4,
        _ => 2,
    };

    public bool IsEffortBar1On => ThinkingBarCount >= 1;

    public bool IsEffortBar2On => ThinkingBarCount >= 2;

    public bool IsEffortBar3On => ThinkingBarCount >= 3;

    public bool IsEffortBar4On => ThinkingBarCount >= 4;

    /// <summary>页脚上下文占用摘要(例如 <c>42% · 84K / 200K</c>)。</summary>
    public string ContextSummaryText => Context is { Window: > 0 } ctx
        ? string.Format(CultureInfo.InvariantCulture, "{0}% · {1} / {2}", ContextPercent, ComposerLogic.WindowText(ctx.Used), ComposerLogic.WindowText(ctx.Window))
        : "";

    partial void OnThinkingChanged(string value) => NotifyThinkingVisuals();

    private void NotifyThinkingVisuals()
    {
        OnPropertyChanged(nameof(CanThink));
        OnPropertyChanged(nameof(ThinkingIndex));
        OnPropertyChanged(nameof(ThinkingBarCount));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
    }

    private void NotifyQueueSummary()
    {
        OnPropertyChanged(nameof(HasQueue));
        OnPropertyChanged(nameof(QueueCount));
        OnPropertyChanged(nameof(FirstQueuedPreview));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
    }

    /// <summary>合并胶囊右侧一键循环思考强度(参考 Octopus <c>CycleEffortCommand</c>)。</summary>
    [RelayCommand]
    private void CycleThinking()
    {
        if (ThinkingChoices.Count <= 1)
        {
            return;
        }

        var next = (ThinkingIndex + 1) % ThinkingChoices.Count;
        SetThinking(ThinkingChoices[next]);
    }

    /// <summary>在模型弹层里用左右键步进思考强度。</summary>
    public bool StepThinking(int delta)
    {
        if (ThinkingChoices.Count <= 1)
        {
            return false;
        }

        var next = Math.Clamp(ThinkingIndex + delta, 0, ThinkingChoices.Count - 1);
        if (next == ThinkingIndex)
        {
            return false;
        }

        SetThinking(ThinkingChoices[next]);
        return true;
    }

    /// <summary>工具行模式胶囊点击:在编码(<c>code</c>)与规划(<c>plan</c>)之间切换。</summary>
    [RelayCommand]
    private Task ToggleModeAsync() =>
        _session is { } session ? SetPlanModeAsync(session, IsPlanMode ? "code" : "plan") : Task.CompletedTask;

    /// <summary>这个模型是否被用户星标置顶。</summary>
    public bool IsModelPinned(string modelKey) => PinnedModelKeys.Contains(modelKey);

    /// <summary>切换模型星标置顶。</summary>
    public void TogglePinModel(string modelKey)
    {
        if (!PinnedModelKeys.Add(modelKey))
        {
            PinnedModelKeys.Remove(modelKey);
        }

        PinnedModelsChanged?.Invoke();
    }

    /// <summary>加入一条选区引用卡片并通知界面聚焦输入框。</summary>
    public void AddQuote(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        Quotes.Add(new ComposerQuoteItem(trimmed, RemoveQuote));
        RememberQuotes();
        RefreshState();
        QuoteAdded?.Invoke();
    }

    private void RemoveQuote(ComposerQuoteItem quote)
    {
        if (!Quotes.Remove(quote))
        {
            return;
        }

        RememberQuotes();
        RefreshState();
    }

    private void RememberQuotes()
    {
        if (_session is { } session)
        {
            _quotesBySession[session] = [.. Quotes];
        }

        OnPropertyChanged(nameof(HasQuotes));
    }

    private void RestoreQuotesForSession(SessionRef? session)
    {
        Quotes.Clear();
        if (session is { } s && _quotesBySession.TryGetValue(s, out var saved))
        {
            foreach (var q in saved)
            {
                Quotes.Add(q);
            }
        }

        OnPropertyChanged(nameof(HasQuotes));
    }

    private void ClearQuotes()
    {
        if (Quotes.Count == 0)
        {
            return;
        }

        Quotes.Clear();
        RememberQuotes();
    }

    /// <summary>把挂着的引用卡片格式化成 Markdown 引用块并置在正文前面。</summary>
    public string ComposeWithQuotes(string text)
    {
        if (Quotes.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder();
        foreach (var quote in Quotes)
        {
            foreach (var line in quote.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                sb.Append("> ");
                sb.AppendLine(line);
            }

            sb.AppendLine();
        }

        if (text.Length > 0)
        {
            sb.Append(text);
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>由上层(<see cref="ConversationViewModel"/>)推入当前会话的历史用户提示,供 ↑ / ↓ 浏览。</summary>
    public void SetHistory(IReadOnlyList<string> prompts) => _history = prompts;

    /// <summary>草稿为空或已在浏览历史时,按 ↑ 回溯上一条用户提示。</summary>
    public bool NavigateHistoryUp()
    {
        if (_history.Count == 0)
        {
            return false;
        }

        if (_historyIndex < 0)
        {
            if (Draft.Length > 0)
            {
                return false;
            }

            _savedDraftBeforeHistory = Draft;
            _historyIndex = _history.Count - 1;
        }
        else if (_historyIndex > 0)
        {
            _historyIndex--;
        }
        else
        {
            return false;
        }

        ApplyHistoryDraft(_history[_historyIndex]);
        return true;
    }

    /// <summary>浏览历史中按 ↓ 前进到下一条,越过最新一条时还原未提交草稿。</summary>
    public bool NavigateHistoryDown()
    {
        if (_historyIndex < 0)
        {
            return false;
        }

        if (_historyIndex < _history.Count - 1)
        {
            _historyIndex++;
            ApplyHistoryDraft(_history[_historyIndex]);
            return true;
        }

        _historyIndex = -1;
        ApplyHistoryDraft(_savedDraftBeforeHistory);
        return true;
    }

    private void ApplyHistoryDraft(string text)
    {
        _applyingHistory = true;
        try
        {
            ReplaceDraft(text);
        }
        finally
        {
            _applyingHistory = false;
        }
    }

    private void ResetHistoryBrowse()
    {
        if (!_applyingHistory)
        {
            _historyIndex = -1;
            _savedDraftBeforeHistory = "";
        }
    }
}
