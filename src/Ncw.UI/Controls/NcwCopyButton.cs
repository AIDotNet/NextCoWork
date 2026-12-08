using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Ncw.UI.Localization;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;

namespace Ncw.UI.Controls;

/// <summary>
/// 带「已复制 ✓」视觉反馈的图标复制按钮(参考 Octopus <c>RichCopyButton</c> / <c>BlockCopyButton</c>,docs/design/03 §13.8):
/// 点击把 <see cref="Value"/> 写入系统剪贴板,图标短时切换为 <see cref="LucideIconKind.Check"/>(<c>Success</c> 色)并附带「已复制」提示,
/// 1.5 秒后自动还原;离开界面树时停止定时器,不留挂起回调。
/// </summary>
public sealed class NcwCopyButton : PlainButton
{
    public static readonly StyledProperty<string?> ValueProperty =
        AvaloniaProperty.Register<NcwCopyButton, string?>(nameof(Value));

    public static readonly StyledProperty<LucideIconKind> IconKindProperty =
        AvaloniaProperty.Register<NcwCopyButton, LucideIconKind>(nameof(IconKind), LucideIconKind.Copy);

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<NcwCopyButton, double>(nameof(IconSize), 13.0);

    private static readonly TimeSpan FeedbackDuration = TimeSpan.FromMilliseconds(1500);

    private readonly LucideIcon _icon;
    private DispatcherTimer? _resetTimer;
    private bool _copied;

    public NcwCopyButton()
    {
        Width = 24;
        Height = 24;
        Padding = new Thickness(0);
        CornerRadius = new CornerRadius(6);
        _icon = new LucideIcon
        {
            Kind = LucideIconKind.Copy,
            Size = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Content = _icon;
        Click += OnCopyClicked;
    }

    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public LucideIconKind IconKind
    {
        get => GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    /// <summary>当前是否处于复制成功确认态(测试用)。</summary>
    public bool IsCopied => _copied;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IconKindProperty && !_copied)
        {
            _icon.Kind = IconKind;
        }
        else if (change.Property == IconSizeProperty)
        {
            _icon.Size = IconSize;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        ResetVisual();
        base.OnDetachedFromVisualTree(e);
    }

    private async void OnCopyClicked(object? sender, RoutedEventArgs e)
    {
        var text = Value;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }

            ShowCopiedFeedback();
        }
        catch
        {
            // 剪贴板异常不能逃出事件处理器
        }
    }

    private void ShowCopiedFeedback()
    {
        _copied = true;
        Classes.Set("copied", true);
        _icon.Kind = LucideIconKind.Check;
        if (this.TryFindResource(ArcDesignTokenKind.Success, ActualThemeVariant, out var brush) && brush is IBrush success)
        {
            _icon.Foreground = success;
        }

        Tooltip.SetTip(this, NcwTexts.Get(NcwTextKind.CopiedLabel));
        StopTimer();
        _resetTimer = new DispatcherTimer { Interval = FeedbackDuration };
        _resetTimer.Tick += OnResetTick;
        _resetTimer.Start();
    }

    private void OnResetTick(object? sender, EventArgs e)
    {
        StopTimer();
        ResetVisual();
    }

    private void ResetVisual()
    {
        _copied = false;
        Classes.Set("copied", false);
        _icon.Kind = IconKind;
        _icon.ClearValue(LucideIcon.ForegroundProperty);
        ClearValue(Tooltip.TipProperty);
    }

    private void StopTimer()
    {
        if (_resetTimer is null)
        {
            return;
        }

        _resetTimer.Stop();
        _resetTimer.Tick -= OnResetTick;
        _resetTimer = null;
    }
}
