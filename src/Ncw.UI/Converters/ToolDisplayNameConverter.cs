using System.Globalization;
using Avalonia.Data.Converters;
using Ncw.UI.Localization;

namespace Ncw.UI.Converters;

/// <summary>内置交互/协作工具的友好本地化展示名;其余工具(如 Bash / Read / MCP 工具)保留原名。</summary>
public sealed class ToolDisplayNameConverter : IValueConverter
{
    public static readonly ToolDisplayNameConverter Instance = new(false);

    /// <summary>审批卡片标题(「需要审批：{友好工具名}」)。</summary>
    public static readonly ToolDisplayNameConverter ApprovalTitle = new(true);

    private readonly bool _asApprovalTitle;

    private ToolDisplayNameConverter(bool asApprovalTitle) => _asApprovalTitle = asApprovalTitle;

    public static string DisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        return raw.ToLowerInvariant() switch
        {
            "askuserquestion" => NcwTexts.Get(NcwTextKind.ToolNameAskUser),
            "exitplanmode" => NcwTexts.Get(NcwTextKind.ToolNameExitPlan),
            "enterplanmode" => NcwTexts.Get(NcwTextKind.ToolNameEnterPlan),
            "todowrite" => NcwTexts.Get(NcwTextKind.ToolNameTodoWrite),
            "websearch" => NcwTexts.Get(NcwTextKind.ToolNameWebSearch),
            "webfetch" => NcwTexts.Get(NcwTextKind.ToolNameWebFetch),
            _ => raw,
        };
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var label = DisplayName(value as string);
        return _asApprovalTitle ? NcwTexts.Format(NcwTextKind.InteractionToolTitle, label) : label;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
