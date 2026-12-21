using Avalonia.Controls;
using Ncw.Client.ViewModels;

namespace Ncw.UI.Views.Desktop.Inspector;

/// <summary>
/// diff 视图(Git 页签、审查页签和主工作区 Diff 标签共用)。纯展示:行模型在 <c>UnifiedDiff</c>,显示方式是 <c>DiffViewModel.Mode</c>。
/// 容器窄于 <see cref="SplitMinWidth"/> 时自动回落到统一模式并隐藏并排切换,避免半栏严重断词。
/// </summary>
public partial class DiffView : UserControl
{
    /// <summary>允许并排对比的最小宽度。</summary>
    public const double SplitMinWidth = 480;

    public DiffView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyWidth(e.NewSize.Width);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ApplyWidth(Bounds.Width);
    }

    private void ApplyWidth(double width)
    {
        if (DataContext is DiffViewModel vm)
        {
            vm.IsNarrow = width > 0 && width < SplitMinWidth;
        }
    }
}
