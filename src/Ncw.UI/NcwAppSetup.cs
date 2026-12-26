using Avalonia;
using TKCode.Arc;
using TKCode.Arc.Mobile;
using TKCode.Arc.Fonts;
using Ncw.UI.Localization;

namespace Ncw.UI;

/// <summary>
/// Avalonia + Arc 的装配,所有宿主(桌面、测试、以后的移动端)都从这里开始。
/// Arc 在 AppBuilder 上注册,App 里不放 Fluent / Simple 主题(AGENTS.md §2)。
/// </summary>
public static class NcwAppSetup
{
    public static AppBuilder UseNcw(this AppBuilder builder) =>
        builder.WithInterFont()   // 正文 Inter(Arc 默认)
               .WithArcFonts()  // 标题 Geist、代码 Geist Mono
               .UseArc(arc => arc
                   .UseLanguages(NcwLanguages.Initial, NcwLanguages.Supported)
                   .UseArcControls()
                   // Arc 1.2.0 起 Markdown 与语法高亮是独立包,各自注册(回复正文、代码块)
                   .UseArcMarkdown()
                   .UseArcHighlighting()
                   // 手机壳的触控组件(arcm:)。桌面壳不用它们,但同一个应用在窄屏下会切到手机壳,所以统一注册
                   .UseArcMobile()
                   // AI 专用组件(TKCode.Arc.Special.Ai):只注册在用的上下文窗口卡片和生成图片揭示(自 1.3.3 起的按需注册,不把其余 AI 组件根进裁剪图)
                   .UseArcSpecialAi(ai =>
                   {
                       ai.UseContextWindow();
                       ai.UseImageReveal();
                   })
                   // DAG 工作流画布(TKCode.Arc.Workflow):由 NcwWorkflowCanvas 薄封装使用
                   .UseArcWorkflow()
                   // 内联视频播放器的主题资源;原生解码后端在点击播放时才加载。
                   .UseArcVideo()
                   // 本程序集的 Arc 资源(界面文字的语言包)
                   .UsePackage("Ncw.UI", static p => TKCode.Arc.Generated.NcwUI.ArcGeneratedAssets.AddTo(p))
                   // 默认深色(docs/design/03 §4);设置页可改为跟随系统和其他强调色(M4)。
                   .WithTheme(t => t.Appearance(ArcAppearance.Dark).Accent(ArcAccentPreset.Blue)));
}
