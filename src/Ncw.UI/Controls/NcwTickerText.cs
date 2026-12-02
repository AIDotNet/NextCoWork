using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using TKCode.Arc.Motion;

namespace Ncw.UI.Controls;

/// <summary>
/// 单行的 ticker 目标文字(docs/design/03 §13.4),来自 Octopus 的 <c>TickerTargetText</c>。三种互不闪烁的更新:
/// <list type="bullet">
/// <item><description><b>流式追加</b>(新文字是旧文字的延续):前缀不动,新增的尾巴从左到右裁剪展开。</description></item>
/// <item><description><b>换行 / 换话题</b>:旧行上滚淡出,新行从下方淡入落位。</description></item>
/// <item><description><b>扫光</b>:仅在活跃(<see cref="AnimateUpdates"/>)且完整级别时,一道高亮从左扫到右。</description></item>
/// </list>
/// <see cref="StepKey"/> 变了(换了一步)和不活跃的行都直接落位,零动画开销;动效级别经 <see cref="NcwMotion.EffectiveLevel"/> 读取:
/// 减弱 = 只有短淡入淡出、没有位移和扫光;关闭 = 全部立即。
/// </summary>
public sealed class NcwTickerText : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<NcwTickerText, string?>(nameof(Text));

    public static readonly StyledProperty<bool> AnimateUpdatesProperty =
        AvaloniaProperty.Register<NcwTickerText, bool>(nameof(AnimateUpdates));

    public static readonly StyledProperty<object?> StepKeyProperty =
        AvaloniaProperty.Register<NcwTickerText, object?>(nameof(StepKey));

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<NcwTickerText>();

    public static readonly StyledProperty<double> FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner<NcwTickerText>();

    public static readonly StyledProperty<FontWeight> FontWeightProperty =
        TextElement.FontWeightProperty.AddOwner<NcwTickerText>();

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<NcwTickerText>();

    /// <summary>换行时旧行上滚、新行落位的位移(px)。</summary>
    private const double RollDistancePx = 5.5;

    /// <summary>换行(完整级别)的淡入淡出时长。减弱级别用 <see cref="NcwMotionTier.Instant"/>,不位移。</summary>
    private static readonly TimeSpan SwapDuration = TimeSpan.FromMilliseconds(210);

    /// <summary>流式追加时新增尾巴的裁剪展开时长。</summary>
    private static readonly TimeSpan RevealDuration = TimeSpan.FromMilliseconds(150);

    private const double ShimmerSweepSeconds = 2.0;
    private const double ShimmerPauseSeconds = 0.7;
    private const double ShimmerBandEm = 2.4;

    private readonly LiveLoop _shimmerLoop;

    private string _currentText = "";
    private string? _exitingText;
    private object? _displayedStepKey;

    private TextLayout? _currentLayout;
    private TextLayout? _currentHighlightLayout;
    private TextLayout? _exitingLayout;
    private double _layoutWidth = double.NaN;
    private double _measuredHeight;
    private bool _layoutDirty = true;

    private MotionValue<double>? _swapProgress;
    private int _swapGeneration;
    private bool _swapVertical;

    private MotionValue<double>? _revealProgress;
    private int _revealGeneration;
    private double _revealFromX;
    private double _revealToX;

    private double _shimmerSweep;
    private double _shimmerPause = 0.2;
    private bool _shimmerStarted;
    private IBrush? _highlightBrush;
    private IBrush? _highlightSourceBrush;

    static NcwTickerText()
    {
        ClipToBoundsProperty.OverrideDefaultValue<NcwTickerText>(true);
        IsHitTestVisibleProperty.OverrideDefaultValue<NcwTickerText>(false);
        VerticalAlignmentProperty.OverrideDefaultValue<NcwTickerText>(VerticalAlignment.Center);
        AffectsMeasure<NcwTickerText>(FontFamilyProperty, FontSizeProperty, FontWeightProperty);
        AffectsRender<NcwTickerText>(ForegroundProperty);
        AutomationProperties.ControlTypeOverrideProperty.OverrideDefaultValue<NcwTickerText>(
            Avalonia.Automation.Peers.AutomationControlType.Text);
    }

    public NcwTickerText()
    {
        _shimmerLoop = new LiveLoop(this, StepShimmer)
        {
            MinimumLevel = ArcMotionLevel.Full,
            ViewportMargin = 64.0,
        };
        _shimmerLoop.RunningChanged += OnShimmerRunningChanged;
        ResourcesChanged += (_, _) => UpdateShimmerLoop();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool AnimateUpdates
    {
        get => GetValue(AnimateUpdatesProperty);
        set => SetValue(AnimateUpdatesProperty, value);
    }

    public object? StepKey
    {
        get => GetValue(StepKeyProperty);
        set => SetValue(StepKeyProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontWeight FontWeight
    {
        get => GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>True while a vertical line-switch roll animation is in flight.</summary>
    internal bool IsSwapAnimating => _swapProgress?.IsAnimating == true;

    /// <summary>True while a streaming tail-reveal animation is in flight.</summary>
    internal bool IsRevealAnimating => _revealProgress?.IsAnimating == true;

    /// <summary>True while any text update transition (roll or reveal) is running.</summary>
    internal bool IsTransitioning => IsSwapAnimating || IsRevealAnimating;

    /// <summary>True while the subtle active-thinking shimmer sweep is running.</summary>
    internal bool IsShimmering => _shimmerLoop.IsRunning;

    internal string CurrentDisplayText => _currentText;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _displayedStepKey = StepKey;
        _currentText = Text ?? "";
        _layoutDirty = true;
        UpdateShimmerLoop();
        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelTransitions();
        _shimmerLoop.Stop();
        DisposeLayouts();
        _measuredHeight = 0;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == StepKeyProperty)
        {
            if (!ReferenceEquals(_displayedStepKey, StepKey))
            {
                CancelTransitions();
                InvalidateVisual();
            }
        }
        else if (change.Property == TextProperty)
        {
            var next = Text ?? "";
            AutomationProperties.SetName(this, next);
            HandleTextChanged(next);
        }
        else if (change.Property == AnimateUpdatesProperty)
        {
            if (!AnimateUpdates)
            {
                CancelTransitions();
            }
            UpdateShimmerLoop();
            InvalidateVisual();
        }
        else if (change.Property == ForegroundProperty)
        {
            _highlightBrush = null;
            _highlightSourceBrush = null;
            _layoutDirty = true;
            InvalidateVisual();
        }
        else if (change.Property == FontFamilyProperty
                 || change.Property == FontSizeProperty
                 || change.Property == FontWeightProperty)
        {
            _layoutDirty = true;
            _measuredHeight = 0;
            InvalidateMeasure();
            InvalidateVisual();
        }
        else if (change.Property == IsVisibleProperty
                 || change.Property == ArcMotion.LevelProperty)
        {
            if (NcwMotion.EffectiveLevel(this) == ArcMotionLevel.Off)
            {
                CancelTransitions();
            }
            UpdateShimmerLoop();
            InvalidateVisual();
        }
    }

    private void HandleTextChanged(string next)
    {
        var previous = _currentText;
        var currentKey = StepKey;
        var sameStep = _displayedStepKey is not null && ReferenceEquals(_displayedStepKey, currentKey);
        _displayedStepKey = currentKey;

        if (string.Equals(previous, next, StringComparison.Ordinal))
        {
            return;
        }

        var level = NcwMotion.EffectiveLevel(this);
        var canAnimate = IsLoaded
            && AnimateUpdates
            && sameStep
            && level != ArcMotionLevel.Off
            && !string.IsNullOrEmpty(previous)
            && !string.IsNullOrEmpty(next);

        if (!canAnimate)
        {
            CancelTransitions();
            _currentText = next;
            _layoutDirty = true;
            InvalidateForTextUpdate();
            return;
        }

        if (IsPrefixContinuation(previous, next))
        {
            // Streaming continuation: reuse cached _currentLayout.Width instead of allocating a temporary TextLayout.
            var constraintWidth = ResolveConstraintWidth();
            var prevWidth = _currentLayout is not null && !_layoutDirty
                ? _currentLayout.Width
                : MeasureSingleLineWidth(TrimTrailingEllipsis(previous), constraintWidth);
            _currentText = next;
            _exitingText = null;
            DisposeLayout(ref _exitingLayout);
            _swapGeneration++;
            _swapProgress?.Stop();

            _layoutDirty = true;
            EnsureLayouts(constraintWidth);
            var nextWidth = _currentLayout?.Width ?? prevWidth;

            if (level == ArcMotionLevel.Full && nextWidth > prevWidth + 2.0)
            {
                StartRevealAnimation(prevWidth, nextWidth);
            }
            else
            {
                _revealGeneration++;
                _revealProgress?.Stop();
            }

            InvalidateForTextUpdate();
            return;
        }

        // Topic / line switch (e.g. reasoning advanced to a new line): smooth vertical roll + crossfade.
        _revealGeneration++;
        _revealProgress?.Stop();

        _exitingText = previous;
        DisposeLayout(ref _exitingLayout);
        _exitingLayout = _currentLayout;
        _currentLayout = null;
        DisposeLayout(ref _currentHighlightLayout);

        _currentText = next;
        _layoutDirty = true;
        StartSwapAnimation(fullMotion: level == ArcMotionLevel.Full);
        InvalidateForTextUpdate();
    }

    private void InvalidateForTextUpdate()
    {
        // Single-line text inside a stretched star column keeps constant height once measured;
        // skipping redundant InvalidateMeasure() prevents full-timeline layout cascades on every streamed token.
        if (_measuredHeight <= 0 || Bounds.Width <= 0)
        {
            InvalidateMeasure();
        }
        InvalidateVisual();
    }

    private async void StartSwapAnimation(bool fullMotion)
    {
        _swapVertical = fullMotion;
        if (_swapProgress is null)
        {
            _swapProgress = new MotionValue<double>(this, 0.0, MotionVectors.Double);
            _swapProgress.Changed += _ => InvalidateVisual();
        }
        _swapProgress.Jump(0.0);
        var generation = ++_swapGeneration;
        var duration = fullMotion ? SwapDuration : NcwMotion.Duration(NcwMotionTier.Instant);
        var arrived = await _swapProgress.AnimateTo(1.0, MotionSpec.Tween(duration, NcwMotion.EnterEasing));
        if (arrived && generation == _swapGeneration)
        {
            _exitingText = null;
            DisposeLayout(ref _exitingLayout);
            InvalidateVisual();
        }
    }

    private async void StartRevealAnimation(double fromX, double toX)
    {
        _revealFromX = fromX;
        _revealToX = toX;
        if (_revealProgress is null)
        {
            _revealProgress = new MotionValue<double>(this, 0.0, MotionVectors.Double);
            _revealProgress.Changed += _ => InvalidateVisual();
        }
        _revealProgress.Jump(0.0);
        var generation = ++_revealGeneration;
        var arrived = await _revealProgress.AnimateTo(1.0, MotionSpec.Tween(RevealDuration, NcwMotion.EnterEasing));
        if (arrived && generation == _revealGeneration)
        {
            InvalidateVisual();
        }
    }

    private void CancelTransitions()
    {
        _swapGeneration++;
        _revealGeneration++;
        _swapProgress?.Dispose();
        _swapProgress = null;
        _revealProgress?.Dispose();
        _revealProgress = null;
        _exitingText = null;
        DisposeLayout(ref _exitingLayout);
    }

    private void UpdateShimmerLoop()
    {
        if (AnimateUpdates && IsVisible && NcwMotion.EffectiveLevel(this) == ArcMotionLevel.Full)
        {
            _shimmerLoop.Start();
        }
        else
        {
            _shimmerLoop.Stop();
            _shimmerSweep = 0.0;
        }
    }

    private void OnShimmerRunningChanged(bool running)
    {
        if (running && !_shimmerStarted)
        {
            _shimmerPause = 0.15;
            _shimmerStarted = true;
        }
        InvalidateVisual();
    }

    private double _shimmerPaintAccum;
    private LinearGradientBrush? _shimmerMask;
    private GradientStop? _shimmerStopLeft;
    private GradientStop? _shimmerStopMid;
    private GradientStop? _shimmerStopRight;

    private bool StepShimmer(double dt)
    {
        if (_shimmerPause > 0.0)
        {
            _shimmerPause -= dt;
            if (_shimmerPause > 0.0) return true;
            dt = -_shimmerPause;
            _shimmerPause = 0.0;
            if (_shimmerSweep >= 1.0) _shimmerSweep = 0.0;
            _shimmerPaintAccum = 1.0;
        }

        _shimmerSweep = Math.Min(1.0, _shimmerSweep + dt / ShimmerSweepSeconds);
        if (_shimmerSweep >= 1.0)
        {
            _shimmerPause = ShimmerPauseSeconds;
            _shimmerPaintAccum = 0.0;
            InvalidateVisual();
            return true;
        }

        // Cap shimmer repaints to ~30fps so subtle idle glow never burns 120fps Skia SaveLayer passes.
        _shimmerPaintAccum += dt;
        if (_shimmerPaintAccum >= (1.0 / 30.0))
        {
            _shimmerPaintAccum = 0.0;
            InvalidateVisual();
        }
        return true;
    }

    private static string TrimTrailingEllipsis(string s) =>
        s.EndsWith('…') ? s[..^1] : s;

    internal static bool IsPrefixContinuation(string previous, string next)
    {
        var prevBase = TrimTrailingEllipsis(previous);
        if (prevBase.Length < 2) return false;
        if (next.StartsWith(prevBase, StringComparison.Ordinal)) return true;

        // Also treat near-identical prefix growth (e.g. trailing punctuation adjusted while streaming) as continuation.
        var minPrefix = Math.Min(prevBase.Length, 14);
        var common = 0;
        var limit = Math.Min(prevBase.Length, next.Length);
        while (common < limit && prevBase[common] == next[common]) common++;
        return common >= minPrefix && next.Length >= prevBase.Length;
    }

    private double ResolveConstraintWidth()
    {
        if (Bounds.Width > 0) return Bounds.Width;
        if (!double.IsNaN(_layoutWidth) && _layoutWidth > 0) return _layoutWidth;
        return double.PositiveInfinity;
    }

    private double MeasureSingleLineWidth(string text, double maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return 0.0;
        var typeface = new Typeface(FontFamily, FontStyle.Normal, FontWeight);
        using var layout = new TextLayout(
            text,
            typeface,
            FontSize,
            Foreground ?? Brushes.Transparent,
            TextAlignment.Left,
            TextWrapping.NoWrap,
            TextTrimming.CharacterEllipsis,
            maxWidth: maxWidth,
            maxLines: 1);
        return layout.Width;
    }

    private void EnsureLayouts(double maxWidth)
    {
        var widthChanged = double.IsNaN(_layoutWidth) || Math.Abs(_layoutWidth - maxWidth) > 0.5;
        if (!_layoutDirty && !widthChanged && _currentLayout is not null)
        {
            return;
        }

        _layoutDirty = false;
        _layoutWidth = maxWidth;
        var typeface = new Typeface(FontFamily, FontStyle.Normal, FontWeight);
        var fg = Foreground ?? Brushes.Transparent;

        DisposeLayout(ref _currentLayout);
        DisposeLayout(ref _currentHighlightLayout);

        _currentLayout = new TextLayout(
            _currentText,
            typeface,
            FontSize,
            fg,
            TextAlignment.Left,
            TextWrapping.NoWrap,
            TextTrimming.CharacterEllipsis,
            maxWidth: maxWidth,
            maxLines: 1);

        if (_exitingText is not null && (widthChanged || _exitingLayout is null))
        {
            DisposeLayout(ref _exitingLayout);
            _exitingLayout = new TextLayout(
                _exitingText,
                typeface,
                FontSize,
                fg,
                TextAlignment.Left,
                TextWrapping.NoWrap,
                TextTrimming.CharacterEllipsis,
                maxWidth: maxWidth,
                maxLines: 1);
        }
    }

    private void EnsureHighlightLayout(double maxWidth)
    {
        if (_currentHighlightLayout is not null) return;
        var typeface = new Typeface(FontFamily, FontStyle.Normal, FontWeight);
        _currentHighlightLayout = new TextLayout(
            _currentText,
            typeface,
            FontSize,
            ResolveHighlightBrush(),
            TextAlignment.Left,
            TextWrapping.NoWrap,
            TextTrimming.CharacterEllipsis,
            maxWidth: maxWidth,
            maxLines: 1);
    }

    private IBrush ResolveHighlightBrush()
    {
        var fg = Foreground;
        if (_highlightBrush is not null && ReferenceEquals(_highlightSourceBrush, fg))
        {
            return _highlightBrush;
        }
        _highlightSourceBrush = fg;
        if (fg is ISolidColorBrush solid)
        {
            var c = solid.Color;
            // Brighten gently in dark mode (or deepen in light mode) so the shimmer band reads cleanly on any theme.
            var lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            byte Mix(byte ch, byte target) => (byte)Math.Clamp((int)Math.Round(ch + (target - ch) * 0.58), 0, 255);
            var target = lum >= 128 ? (byte)255 : (byte)20;
            _highlightBrush = new ImmutableSolidColorBrush(Color.FromArgb(c.A, Mix(c.R, target), Mix(c.G, target), Mix(c.B, target)));
        }
        else
        {
            // 不是纯色画刷(渐变等):没法按亮度混合,扫光层直接用原画刷
            _highlightBrush = fg ?? Brushes.Transparent;
        }
        return _highlightBrush;
    }

    private void DisposeLayouts()
    {
        DisposeLayout(ref _currentLayout);
        DisposeLayout(ref _currentHighlightLayout);
        DisposeLayout(ref _exitingLayout);
    }

    private static void DisposeLayout(ref TextLayout? layout)
    {
        layout?.Dispose();
        layout = null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0.0, availableSize.Width);
        EnsureLayouts(maxWidth);
        var h = Math.Max(_currentLayout?.Height ?? 0.0, FontSize * 1.25);
        _measuredHeight = h;
        var w = Math.Min(_currentLayout?.Width ?? 0.0, availableSize.Width);
        return new Size(double.IsInfinity(w) ? 0.0 : w, h);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        EnsureLayouts(bounds.Width);
        if (_currentLayout is null) return;

        var yCenter = Math.Max(0.0, (bounds.Height - _currentLayout.Height) * 0.5);

        // 1. Outgoing line during vertical line-switch roll.
        var swapActive = _exitingLayout is not null && _swapProgress is { IsAnimating: true };
        if (swapActive)
        {
            var p = Math.Clamp(_swapProgress!.Value, 0.0, 1.0);
            var exitOpacity = 1.0 - p;
            if (exitOpacity > 0.01)
            {
                var exitY = yCenter - (_swapVertical ? RollDistancePx * p : 0.0);
                using (context.PushOpacity(exitOpacity))
                {
                    _exitingLayout!.Draw(context, new Point(0, exitY));
                }
            }

            var enterY = yCenter + (_swapVertical ? RollDistancePx * (1.0 - p) : 0.0);
            using (context.PushOpacity(p))
            {
                DrawCurrentLine(context, bounds, enterY);
            }
            return;
        }

        // 2. Streaming continuation: zero-allocation clip reveal on the newly appended tail (no per-frame SaveLayer).
        if (_revealProgress is { IsAnimating: true })
        {
            var p = Math.Clamp(_revealProgress.Value, 0.0, 1.0);
            var textWidth = Math.Max(1.0, Math.Min(bounds.Width, _currentLayout.Width));
            var clipWidth = Math.Clamp(_revealFromX + (_revealToX - _revealFromX) * p, 0.0, textWidth);
            if (clipWidth < textWidth - 0.5)
            {
                using (context.PushClip(new Rect(0, 0, clipWidth, bounds.Height)))
                {
                    DrawCurrentLine(context, bounds, yCenter);
                }
                return;
            }
        }

        // 3. Resting line (plus optional subtle shimmer while active thinking).
        DrawCurrentLine(context, bounds, yCenter);
    }

    private void DrawCurrentLine(DrawingContext context, Rect bounds, double y)
    {
        _currentLayout!.Draw(context, new Point(0, y));

        if (!AnimateUpdates || !_shimmerLoop.IsRunning || _shimmerPause > 0.0 || _currentText.Length == 0)
        {
            return;
        }

        var textWidth = Math.Min(bounds.Width, _currentLayout.Width);
        if (textWidth <= 4.0) return;

        EnsureHighlightLayout(bounds.Width);
        if (_currentHighlightLayout is null) return;

        var bandHalf = Math.Max(18.0, FontSize * ShimmerBandEm);
        var center = _shimmerSweep * (textWidth + 2.0 * bandHalf) - bandHalf;
        var left = Math.Clamp((center - bandHalf) / textWidth, 0.0, 1.0);
        var mid = Math.Clamp(center / textWidth, 0.0, 1.0);
        var right = Math.Clamp((center + bandHalf) / textWidth, 0.0, 1.0);
        if (right <= left + 0.001) return;

        if (_shimmerMask is null)
        {
            _shimmerStopLeft = new GradientStop(Color.FromArgb(0, 255, 255, 255), left);
            _shimmerStopMid = new GradientStop(Color.FromArgb(215, 255, 255, 255), mid);
            _shimmerStopRight = new GradientStop(Color.FromArgb(0, 255, 255, 255), right);
            _shimmerMask = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops = [_shimmerStopLeft, _shimmerStopMid, _shimmerStopRight],
            };
        }
        else
        {
            _shimmerStopLeft!.Offset = left;
            _shimmerStopMid!.Offset = mid;
            _shimmerStopRight!.Offset = right;
        }

        using (context.PushOpacityMask(_shimmerMask, new Rect(0, 0, textWidth, bounds.Height)))
        {
            _currentHighlightLayout.Draw(context, new Point(0, y));
        }
    }
}
