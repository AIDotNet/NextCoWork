using Avalonia.Controls;
using Ncw.Client.ViewModels;
using Ncw.UI.Converters;

namespace Ncw.UI.Views.Desktop.Management;

/// <summary>用量页。图表的轴文字格式(日期、紧凑数字)与 KPI 卡片 3×2 / 2×3 响应式网格是纯显示(AOT 安全,不用反射绑定)。</summary>
public partial class UsagePage : UserControl
{
    private const double TwoColumnBelow = 460;
    private int _kpiColumns = 3;

    public UsagePage()
    {
        InitializeComponent();
        DailyChart.XAxisFormatter = x => x is DateOnly d ? d.ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
        DailyChart.XLabelFormatter = x => x is DateOnly d ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "";
        DailyChart.TickFormatter = v => UsageView.Compact((long)v);
        DailyChart.ValueFormat = "N0";
        SizeChanged += (_, e) => UpdateKpiGrid(e.NewSize.Width);
    }

    private void UpdateKpiGrid(double width)
    {
        var cols = width > 0 && width < TwoColumnBelow ? 2 : 3;
        if (cols == _kpiColumns)
        {
            return;
        }

        _kpiColumns = cols;
        KpiGrid.ColumnDefinitions = cols == 2 ? new ColumnDefinitions("*,*") : new ColumnDefinitions("*,*,*");
        KpiGrid.RowDefinitions = cols == 2 ? new RowDefinitions("Auto,Auto,Auto") : new RowDefinitions("Auto,Auto");
        for (var i = 0; i < KpiGrid.Children.Count; i++)
        {
            Grid.SetRow(KpiGrid.Children[i], i / cols);
            Grid.SetColumn(KpiGrid.Children[i], i % cols);
        }
    }
}
