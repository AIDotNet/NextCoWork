using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ncw.Client.ViewModels;
using Ncw.UI.Controls;

namespace Ncw.UI.Views.Desktop.Conversation;

/// <summary>
/// 虚拟化转录列表(<see cref="ConversationView"/> 与 <see cref="Inspector.SubagentsPane"/> 共用)。
/// 暴露内部 <see cref="ItemsControl"/>(<see cref="Inner"/>)供宿主接入滚动跟踪、动画复位、工作区缩进与选区引用条。
/// </summary>
public partial class TranscriptList : UserControl
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<TranscriptList, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<bool> IsReadOnlyProperty =
        AvaloniaProperty.Register<TranscriptList, bool>(nameof(IsReadOnly));

    public static readonly StyledProperty<Thickness> ContentMarginProperty =
        AvaloniaProperty.Register<TranscriptList, Thickness>(nameof(ContentMargin), new Thickness(16, 12));

    private string? _selectedText;
    private Border? _touchOpenMsg;
    private Point? _touchPressPoint;

    public TranscriptList()
    {
        InitializeComponent();
        Transcript.ContainerPrepared += OnContainerPrepared;
        Transcript.ContainerClearing += (_, e) =>
        {
            NcwMotion.Rest(e.Container);
            e.Container.Classes.Set("groupMember", false);
            e.Container.Margin = default;
            if (_touchOpenMsg is not null && e.Container.IsVisualAncestorOf(_touchOpenMsg))
            {
                SetTouchOpen(null);
            }
        };
        AddHandler(PointerPressedEvent, OnTranscriptPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnTranscriptPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, (_, _) => HideSelectionBar(), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public ItemsControl Inner => Transcript;

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public bool IsReadOnly
    {
        get => GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    public Thickness ContentMargin
    {
        get => GetValue(ContentMarginProperty);
        set => SetValue(ContentMarginProperty, value);
    }

    /// <summary>当前浮出的选区条是否可见(测试用)。</summary>
    internal bool IsSelectionBarVisible => SelectionBar.IsVisible;

    /// <summary>隐藏选区引用条。</summary>
    public void HideSelectionBar()
    {
        _selectedText = null;
        SelectionBar.IsVisible = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsReadOnlyProperty)
        {
            Classes.Set("readonly", IsReadOnly);
            if (IsReadOnly)
            {
                HideSelectionBar();
            }
        }
    }

    private void OnTranscriptPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _touchPressPoint = e.GetPosition(this);
        if (e.Source is Visual v && v.FindAncestorOfType<Border>(includeSelf: true) == SelectionBar)
        {
            return;
        }

        HideSelectionBar();
    }

    private void OnTranscriptPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (IsReadOnly || (e.Source is Visual v && v.FindAncestorOfType<Border>(includeSelf: true) == SelectionBar))
        {
            return;
        }

        var releasePoint = e.GetPosition(this);
        var source = e.Source as Visual;
        if (NcwDensity.GetIsTouch(this) && _touchPressPoint is { } press && (releasePoint - press) is var delta && ((delta.X * delta.X) + (delta.Y * delta.Y)) < 100)
        {
            ToggleTouchMessageTools(source);
        }

        _touchPressPoint = null;
        // 延后到 Input 之后,等 SelectableTextBlock / NcwMarkdown 完成本次释放后的选区更新
        Dispatcher.UIThread.Post(() => TryShowSelectionBar(source, releasePoint), DispatcherPriority.Input);
    }

    /// <summary>移动端(touch)轻点消息行切换操作工具条(03 §14.7):点中行内按钮不干预,再点同一行或空白处收起。</summary>
    private void ToggleTouchMessageTools(Visual? source)
    {
        if (source is null || source.FindAncestorOfType<Avalonia.Controls.Button>(includeSelf: true) is not null)
        {
            return;
        }

        var msg = source.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("msg"));
        SetTouchOpen(msg == _touchOpenMsg ? null : msg);
    }

    private void SetTouchOpen(Border? target)
    {
        if (_touchOpenMsg == target)
        {
            return;
        }

        _touchOpenMsg?.Classes.Set("touchOpen", false);
        _touchOpenMsg = target;
        _touchOpenMsg?.Classes.Set("touchOpen", true);
    }

    private void TryShowSelectionBar(Visual? source, Point anchor)
    {
        var text = ExtractSelectedText(source);
        if (string.IsNullOrWhiteSpace(text))
        {
            HideSelectionBar();
            return;
        }

        _selectedText = text.Trim();
        SelectionBar.IsVisible = true;
        SelectionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var barW = Math.Max(120, SelectionBar.DesiredSize.Width);
        var barH = Math.Max(30, SelectionBar.DesiredSize.Height);
        var x = Math.Clamp(anchor.X - (barW / 2.0), 8, Math.Max(8, Bounds.Width - barW - 8));
        var y = anchor.Y - barH - 12;
        if (y < 8)
        {
            y = Math.Min(Math.Max(8, Bounds.Height - barH - 8), anchor.Y + 14);
        }

        SelectionBar.Margin = new Thickness(x, y, 0, 0);
    }

    private string? ExtractSelectedText(Visual? source)
    {
        if (source is not null)
        {
            if (source.FindAncestorOfType<SelectableTextBlock>(includeSelf: true) is { SelectedText.Length: > 0 } tb)
            {
                return tb.SelectedText;
            }

            if (source.FindAncestorOfType<NcwMarkdown>(includeSelf: true) is { } md)
            {
                var mdSelected = md.GetSelectedMarkdown();
                if (!string.IsNullOrWhiteSpace(mdSelected))
                {
                    return mdSelected;
                }

                var plain = md.GetSelectedText();
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    return plain;
                }
            }
        }

        foreach (var md in this.GetVisualDescendants().OfType<NcwMarkdown>())
        {
            var mdSelected = md.GetSelectedMarkdown();
            if (!string.IsNullOrWhiteSpace(mdSelected))
            {
                return mdSelected;
            }

            var plain = md.GetSelectedText();
            if (!string.IsNullOrWhiteSpace(plain))
            {
                return plain;
            }
        }

        foreach (var tb in this.GetVisualDescendants().OfType<SelectableTextBlock>())
        {
            if (!string.IsNullOrWhiteSpace(tb.SelectedText))
            {
                return tb.SelectedText;
            }
        }

        return null;
    }

    private void OnQuoteSelectionClick(object? sender, RoutedEventArgs e)
    {
        var text = _selectedText;
        HideSelectionBar();
        if (!string.IsNullOrWhiteSpace(text))
        {
            this.FindAncestorOfType<ConversationView>()?.QuoteSelection(text);
        }
    }

    private async void OnCopySelectionClick(object? sender, RoutedEventArgs e)
    {
        var text = _selectedText;
        HideSelectionBar();
        if (string.IsNullOrWhiteSpace(text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 剪贴板不可用时不打断对话
        }
    }

    private void OnContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        // 展开着的分组(「工作区」、连续工具分组)成员按层缩进并画 1.5px 左边框(容器会被回收复用,每次都要重写)
        var depth = e.Container.DataContext is RowViewModel row ? row.GroupDepth : 0;
        e.Container.Classes.Set("groupMember", depth > 0);
        e.Container.Margin = depth > 0 ? new Thickness(7 + ((depth - 1) * 14), 0, 0, 0) : default;
    }

    /// <summary>缩略图被实例化并挂上视觉树(虚拟化列表只给视野附近的行实例化):这时才向设备取字节,滚出去没挂上的不取。</summary>
    private void OnThumbAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if ((sender as Control)?.DataContext is ImageThumbViewModel thumb)
        {
            _ = thumb.EnsureLoadedAsync();
        }
    }

    private void OnOpenImage(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ImageThumbViewModel thumb)
        {
            this.FindAncestorOfType<ConversationView>()?.OpenImage(thumb);
        }
    }

    private void OnToggleThinking(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ThinkingRowViewModel row)
        {
            if (!row.IsExpanded)
            {
                this.FindAncestorOfType<ConversationView>()?.PauseFollowing();
            }

            row.IsExpanded = !row.IsExpanded;
        }
    }

    private void OnUserMessageToggled(object? sender, bool isExpanded)
    {
        if (isExpanded)
        {
            this.FindAncestorOfType<ConversationView>()?.PauseFollowing();
        }
    }

    private void OnToggleGroup(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is IGroupHeaderRowViewModel row)
        {
            if (!row.IsExpanded)
            {
                this.FindAncestorOfType<ConversationView>()?.PauseFollowing();
            }

            row.IsExpanded = !row.IsExpanded;
        }
    }
}
