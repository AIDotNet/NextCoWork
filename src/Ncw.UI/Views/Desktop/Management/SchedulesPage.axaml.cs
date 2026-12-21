using Avalonia.Controls;
using Ncw.Client.ViewModels;
using Ncw.UI.Controls;
using Ncw.UI.Localization;
using TKCode.Arc;

namespace Ncw.UI.Views.Desktop.Management;

public partial class SchedulesPage : UserControl
{
    public SchedulesPage() => InitializeComponent();

    /// <summary>每张定时任务卡片的「⋯」菜单:编辑与标红删除收敛进菜单,与 MCP / 供应商卡片一致(docs/design/03 §11.6)。</summary>
    private void OnRowMenuDataContext(object? sender, EventArgs e)
    {
        if (sender is NcwDropdownMenu { DataContext: ScheduleTaskRowViewModel row } menu)
        {
            NcwMenus.Populate(menu,
            [
                new NcwMenus.Item(NcwTexts.Get(NcwTextKind.Edit), row.EditCommand) { Glyph = ArcIcons.Pencil },
                new NcwMenus.Item(NcwTexts.Get(NcwTextKind.DeleteLabel), row.AskDeleteCommand, IsDestructive: true, SeparatorBefore: true) { Glyph = ArcIcons.Trash2 },
            ]);
        }
    }
}
