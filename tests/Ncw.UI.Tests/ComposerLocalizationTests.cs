using Avalonia.Headless.XUnit;
using Ncw.UI.Localization;
using TKCode.Arc.Localization;

namespace Ncw.UI.Tests;

/// <summary>输入框的上下文窗口说明:中英文都必须解释「有效窗口」和 272K 分界，避免把模型协议窗口当成默认可用窗口。</summary>
public class ComposerLocalizationTests
{
    [AvaloniaFact]
    public void The_context_usage_hint_exists_in_both_languages_and_explains_the_effective_window()
    {
        ArcLanguage.Set(LanguageTags.EnUS);
        var en = NcwTexts.Get(NcwTextKind.ContextUsageHint);
        ArcLanguage.Set(LanguageTags.ZhCN);
        var zh = NcwTexts.Get(NcwTextKind.ContextUsageHint);

        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.False(string.IsNullOrWhiteSpace(zh));
        Assert.NotEqual(en, zh);
        Assert.Contains("272K", en);
        Assert.Contains("272K", zh);
        Assert.Contains("maximum context", en, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("最大上下文", zh);
    }
}
