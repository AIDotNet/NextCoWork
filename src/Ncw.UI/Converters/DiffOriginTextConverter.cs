using System.Globalization;
using Avalonia.Data.Converters;
using Ncw.Client.ViewModels;
using Ncw.UI.Localization;

namespace Ncw.UI.Converters;

/// <summary>主工作区 Diff 标签页来源 → 本地化文字(工作区改动 / 暂存区 / 改动审查)。</summary>
public sealed class DiffOriginTextConverter : IValueConverter
{
    public static readonly DiffOriginTextConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        DiffTabOrigin.GitStaged => NcwTexts.Get(NcwTextKind.DiffOriginStaged),
        DiffTabOrigin.Review => NcwTexts.Get(NcwTextKind.DiffOriginReview),
        DiffTabOrigin.GitWorkingTree => NcwTexts.Get(NcwTextKind.DiffOriginWorkingTree),
        _ => null,
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
