using Avalonia;
using Avalonia.Controls;

namespace Ncw.UI.Controls;

/// <summary>
/// 工作区标签栏容器:子元素 0 为可横向滚动的标签条,子元素 1 为紧跟在后的「+」按钮。
/// 标签放得下时「+」紧贴最后一个标签;标签溢出时容器把剩余宽度全给滚动条并把「+」钉在可见右缘,不被挤出裁切。
/// </summary>
public sealed class NcwTabStripHost : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<NcwTabStripHost, double>(nameof(Spacing), 4);

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0)
        {
            return default;
        }

        if (Children.Count == 1)
        {
            Children[0].Measure(availableSize);
            return Children[0].DesiredSize;
        }

        var lead = Children[0];
        var trail = Children[1];
        var spacing = Spacing;
        trail.Measure(availableSize);
        var trailWidth = trail.DesiredSize.Width;
        var leadMax = double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(0, availableSize.Width - trailWidth - spacing);
        lead.Measure(new Size(leadMax, availableSize.Height));
        var leadWidth = double.IsInfinity(leadMax) ? lead.DesiredSize.Width : Math.Min(lead.DesiredSize.Width, leadMax);
        var height = Math.Max(lead.DesiredSize.Height, trail.DesiredSize.Height);
        return new Size(leadWidth + spacing + trailWidth, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0)
        {
            return finalSize;
        }

        if (Children.Count == 1)
        {
            Children[0].Arrange(new Rect(finalSize));
            return finalSize;
        }

        var lead = Children[0];
        var trail = Children[1];
        var spacing = Spacing;
        var trailWidth = trail.DesiredSize.Width;
        var maxLead = Math.Max(0, finalSize.Width - trailWidth - spacing);
        var leadWidth = Math.Min(lead.DesiredSize.Width, maxLead);
        lead.Arrange(new Rect(0, 0, leadWidth, finalSize.Height));
        trail.Arrange(new Rect(leadWidth + spacing, 0, trailWidth, finalSize.Height));
        return finalSize;
    }
}
