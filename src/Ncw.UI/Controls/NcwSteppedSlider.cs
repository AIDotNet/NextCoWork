using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Motion;

namespace Ncw.UI.Controls;

/// <summary>
/// 步进式胶囊滑块(参考 Octopus <c>SteppedPillSlider</c>,docs/design/03 §13.8):
/// 用于模型弹层底部的思考强度调节。带离散刻度点、强调色填充轨、圆角滑块拇指(完整级别走 Arc 弹簧吸附)、
/// 可点选的步骤标签、指针拖动捕获与左右方向键控制;颜色全部从 Arc token 解析,不写死色值。
/// </summary>
public sealed class NcwSteppedSlider : Control
{
    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<NcwSteppedSlider, IReadOnlyList<string>?>(nameof(Labels));

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<NcwSteppedSlider, int>(nameof(SelectedIndex), 0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowLabelsProperty =
        AvaloniaProperty.Register<NcwSteppedSlider, bool>(nameof(ShowLabels), true);

    private const double TrackHeight = 18.0;
    private const double TrackTop = 4.0;
    private const double TrackAreaHeight = 26.0;
    private const double LabelAreaHeight = 18.0;
    private const double EdgePad = 12.0;
    private const double ThumbRadiusRest = 10.5;
    private const double ThumbRadiusHover = 11.2;
    private const double ThumbRadiusDrag = 11.8;
    private const double TickRadius = 2.2;

    private MotionValue<double>? _motion;
    private double _displayFraction;
    private bool _isDragging;
    private bool _isHovering;
    private int _hoveredLabel = -1;

    static NcwSteppedSlider()
    {
        FocusableProperty.OverrideDefaultValue<NcwSteppedSlider>(true);
        ClipToBoundsProperty.OverrideDefaultValue<NcwSteppedSlider>(false);
        AffectsMeasure<NcwSteppedSlider>(LabelsProperty, ShowLabelsProperty);
        AffectsRender<NcwSteppedSlider>(LabelsProperty, SelectedIndexProperty, ShowLabelsProperty, IsEnabledProperty);
    }

    public NcwSteppedSlider()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public IReadOnlyList<string>? Labels
    {
        get => GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public bool ShowLabels
    {
        get => GetValue(ShowLabelsProperty);
        set => SetValue(ShowLabelsProperty, value);
    }

    /// <summary>当前展示的进度比例(0–1,供动效测试断言中间帧与终态)。</summary>
    internal double DisplayFraction => _displayFraction;

    private int StepCount => Labels?.Count ?? 0;

    private int ClampedIndex => StepCount <= 1 ? 0 : Math.Clamp(SelectedIndex, 0, StepCount - 1);

    private double FractionOf(int index) => StepCount <= 1 ? 0.0 : Math.Clamp(index / (double)(StepCount - 1), 0.0, 1.0);

    private int IndexOf(double fraction) => StepCount <= 1 ? 0 : Math.Clamp((int)Math.Round(fraction * (StepCount - 1)), 0, StepCount - 1);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 240.0 : Math.Max(80.0, availableSize.Width);
        var height = ShowLabels && StepCount > 0 ? TrackAreaHeight + LabelAreaHeight : TrackAreaHeight;
        return new Size(width, height);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _displayFraction = FractionOf(ClampedIndex);
        EnsureMotion(_displayFraction);
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isDragging = false;
        _isHovering = false;
        _hoveredLabel = -1;
        DisposeMotion();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedIndexProperty || change.Property == LabelsProperty)
        {
            var target = FractionOf(ClampedIndex);
            if (!_isDragging)
            {
                if (VisualRoot is not null && change.Property == SelectedIndexProperty)
                {
                    AnimateTo(target);
                }
                else
                {
                    JumpTo(target);
                }
            }
        }
    }

    private void EnsureMotion(double initial)
    {
        if (_motion is not null)
        {
            return;
        }

        _motion = new MotionValue<double>(this, initial, MotionVectors.Double);
        _motion.Changed += OnMotionUpdated;
    }

    private void DisposeMotion()
    {
        if (_motion is null)
        {
            return;
        }

        _motion.Changed -= OnMotionUpdated;
        _motion.Dispose();
        _motion = null;
    }

    private void OnMotionUpdated(double value)
    {
        _displayFraction = value;
        InvalidateVisual();
    }

    private void JumpTo(double target)
    {
        _displayFraction = target;
        _motion?.Jump(target);
        InvalidateVisual();
    }

    private void AnimateTo(double target)
    {
        if (NcwMotion.EffectiveLevel(this) != ArcMotionLevel.Full || !this.IsAttachedToVisualTree())
        {
            JumpTo(target);
            return;
        }

        EnsureMotion(_displayFraction);
        _motion!.AnimateTo(target, MotionSpec.Spring(ArcSpring.Settle));
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isHovering = true;
        UpdateHoverLabel(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovering = false;
        _hoveredLabel = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || StepCount <= 1 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        var point = e.GetPosition(this);
        if (ShowLabels && point.Y > TrackAreaHeight)
        {
            var index = HitTestLabel(point.X);
            if (index >= 0)
            {
                SetCurrentValue(SelectedIndexProperty, index);
                e.Handled = true;
                return;
            }
        }

        _isDragging = true;
        e.Pointer.Capture(this);
        ApplyDragPosition(point.X);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        if (_isDragging)
        {
            ApplyDragPosition(point.X);
            e.Handled = true;
            return;
        }

        UpdateHoverLabel(point);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        e.Pointer.Capture(null);
        AnimateTo(FractionOf(ClampedIndex));
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        AnimateTo(FractionOf(ClampedIndex));
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled || StepCount <= 1)
        {
            return;
        }

        var next = e.Key switch
        {
            Key.Left or Key.Down => Math.Max(0, ClampedIndex - 1),
            Key.Right or Key.Up => Math.Min(StepCount - 1, ClampedIndex + 1),
            Key.Home => 0,
            Key.End => StepCount - 1,
            _ => -1,
        };
        if (next < 0)
        {
            return;
        }

        SetCurrentValue(SelectedIndexProperty, next);
        e.Handled = true;
    }

    private void ApplyDragPosition(double x)
    {
        var usable = Math.Max(1.0, Bounds.Width - (EdgePad * 2));
        var fraction = Math.Clamp((x - EdgePad) / usable, 0.0, 1.0);
        JumpTo(fraction);
        var snapped = IndexOf(fraction);
        if (snapped != ClampedIndex)
        {
            SetCurrentValue(SelectedIndexProperty, snapped);
        }
    }

    private int HitTestLabel(double x)
    {
        if (StepCount <= 1)
        {
            return -1;
        }

        var usable = Math.Max(1.0, Bounds.Width - (EdgePad * 2));
        var best = -1;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < StepCount; i++)
        {
            var cx = EdgePad + (usable * FractionOf(i));
            var dist = Math.Abs(x - cx);
            if (dist < bestDistance)
            {
                bestDistance = dist;
                best = i;
            }
        }

        return best;
    }

    private void UpdateHoverLabel(Point point)
    {
        var next = ShowLabels && point.Y > TrackAreaHeight ? HitTestLabel(point.X) : -1;
        if (next != _hoveredLabel)
        {
            _hoveredLabel = next;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        if (width <= EdgePad * 2 || StepCount == 0)
        {
            return;
        }

        var trackBg = ResolveBrush(ArcDesignTokenKind.SurfaceMuted, Brushes.Gray);
        var trackBorder = ResolveBrush(ArcDesignTokenKind.Border, Brushes.Gray);
        var accent = ResolveBrush(ArcDesignTokenKind.Accent, Brushes.DodgerBlue);
        var accentStrong = ResolveBrush(ArcDesignTokenKind.AccentStrong, accent);
        var thumbBg = ResolveBrush(ArcDesignTokenKind.SurfaceRaised, Brushes.White);
        var thumbBorder = ResolveBrush(ArcDesignTokenKind.BorderStrong, trackBorder);
        var tickRest = ResolveBrush(ArcDesignTokenKind.BorderStrong, trackBorder);
        var fg = ResolveBrush(ArcDesignTokenKind.Foreground, Brushes.White);
        var muted = ResolveBrush(ArcDesignTokenKind.TextMuted, Brushes.Gray);

        var trackRect = new Rect(0, TrackTop, width, TrackHeight);
        var trackRadius = TrackHeight / 2.0;

        using (context.PushOpacity(IsEnabled ? 1.0 : 0.45))
        {
            // 轨道底色与描边
            context.DrawRectangle(trackBg, new Pen(trackBorder, 1), trackRect.Deflate(0.5), trackRadius, trackRadius);

            var usable = width - (EdgePad * 2);
            var fraction = Math.Clamp(_displayFraction, 0.0, 1.0);
            var thumbX = EdgePad + (usable * fraction);
            var thumbY = TrackTop + (TrackHeight / 2.0);

            // 强调色已选填充轨
            var fillRight = Math.Min(width, thumbX + trackRadius);
            if (fillRight > 2 && StepCount > 1)
            {
                var fillRect = new Rect(0, TrackTop, fillRight, TrackHeight);
                context.DrawRectangle(accent, null, fillRect, trackRadius, trackRadius);
            }

            // 离散刻度点
            for (var i = 0; i < StepCount; i++)
            {
                var cx = EdgePad + (usable * FractionOf(i));
                if (Math.Abs(cx - thumbX) < ThumbRadiusRest + 1)
                {
                    continue;
                }

                var passed = cx < thumbX;
                context.DrawEllipse(passed ? thumbBg : tickRest, null, new Point(cx, thumbY), TickRadius, TickRadius);
            }

            // 圆形拇指
            var radius = _isDragging ? ThumbRadiusDrag : _isHovering ? ThumbRadiusHover : ThumbRadiusRest;
            context.DrawEllipse(thumbBg, new Pen(IsFocused || _isDragging ? accentStrong : thumbBorder, 1.2), new Point(thumbX, thumbY), radius, radius);

            // 底部步骤标签
            if (ShowLabels && Labels is { Count: > 0 } labels)
            {
                var fontFamily = ResolveFontFamily();
                var labelY = TrackAreaHeight + 2;
                for (var i = 0; i < labels.Count; i++)
                {
                    var isSelected = i == ClampedIndex;
                    var isHovered = i == _hoveredLabel;
                    var brush = isSelected ? fg : isHovered ? accentStrong : muted;
                    var weight = isSelected ? FontWeight.SemiBold : FontWeight.Normal;
                    var formatted = new FormattedText(
                        labels[i],
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        new Typeface(fontFamily, FontStyle.Normal, weight),
                        10.5,
                        brush);
                    var cx = StepCount <= 1 ? width / 2.0 : EdgePad + (usable * FractionOf(i));
                    var tx = i == 0
                        ? Math.Max(0, cx - (formatted.Width * 0.25))
                        : i == labels.Count - 1
                            ? Math.Min(width - formatted.Width, cx - (formatted.Width * 0.75))
                            : Math.Clamp(cx - (formatted.Width / 2.0), 0, Math.Max(0, width - formatted.Width));
                    context.DrawText(formatted, new Point(tx, labelY));
                }
            }
        }
    }

    private IBrush ResolveBrush(ArcDesignTokenKind kind, IBrush fallback)
    {
        if (this.TryFindResource(kind, ActualThemeVariant, out var value) && value is IBrush brush)
        {
            return brush;
        }

        return fallback;
    }

    private FontFamily ResolveFontFamily() => TextElement.GetFontFamily(this);
}
