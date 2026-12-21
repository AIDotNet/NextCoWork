using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Ncw.Client.Stores;
using Ncw.Client.ViewModels;
using Ncw.UI.Chrome;
using Ncw.UI.Controls;
using Ncw.UI.Views.Desktop;
using Ncw.UI.Views.Desktop.Conversation;
using TKCode.Arc;
using TKCode.Arc.Motion;
using static Ncw.UI.Tests.ConversationFixtures;

namespace Ncw.UI.Tests;

/// <summary>
/// 对话界面 Octopus 视觉与交互补齐项(docs/design/03 §13.2 / §13.5 / §13.6)的无头 UI 与动效断言:
/// 用户长消息 8 行折叠、思考块流式单行 <see cref="NcwTickerText"/> 与 220px 正文限高、
/// 展开分组的 1.5px 左轨、diff 行底色、空会话起步建议按压缩放、紧凑「回到最新」按钮。
/// </summary>
public class OctopusConversationUiTests : IDisposable
{
    public void Dispose()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        ArcTheme.Apply(t => t.Appearance(ArcAppearance.Dark));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    private static void Dispatch(int rounds = 4)
    {
        for (var i = 0; i < rounds; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static (Window Window, DesktopShell Shell, ShellViewModel Vm) Render(ClientStores stores, double width = 1200, bool dark = true, double height = 860)
    {
        ArcTheme.Apply(t => t.Appearance(dark ? ArcAppearance.Dark : ArcAppearance.Light));
        Ncw.UI.Converters.RelativeTimeConverter.Clock = new FixedClock(Now);
        var vm = new ShellViewModel(stores, new FixedClock(Now));
        var shell = new DesktopShell { DataContext = vm, Chrome = new WindowChrome(78, false) };
        var window = new Window { Width = width, Height = height, Content = shell };
        window.Show();
        Dispatch();
        return (window, shell, vm);
    }

    private static void Snapshot(Window window, string name)
    {
        Dispatch();
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, $"{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_long_user_message_collapses_at_8_lines_and_expands_on_demand(bool dark)
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var longPrompt = string.Join('\n', Enumerable.Range(1, 16).Select(i => $"第 {i} 条需求:把对话界面的长提问默认折叠到 8 行以内,避免一整屏都是用户输入。"));
        var stores = Base("s-ncw-1");
        Session(stores, "s-ncw-1",
        [
            User("u1", longPrompt, minutesAgo: 3),
            Assistant("a1", 2, Text("收到,超过 8 行的提问默认折叠,点击可展开全文。")),
        ]);

        var (window, shell, vm) = Render(stores, 1200, dark);
        var userRow = vm.Conversation.Rows.OfType<UserRowViewModel>().Single();
        var clamp = shell.GetVisualDescendants().OfType<NcwExpandableContent>().Single();

        Assert.Equal(8, clamp.Lines);
        Assert.False(userRow.IsExpanded);
        Assert.True(clamp.IsOverflowing);
        var collapsedHeight = clamp.Bounds.Height;
        var collapsedEstimate = TranscriptHeights.Instance.Estimate(userRow, 800)!.Value;
        Snapshot(window, $"convo-long-user-collapsed-1200-{(dark ? "dark" : "light")}");

        userRow.IsExpanded = true;
        Dispatch();

        Assert.True(clamp.IsExpanded);
        Assert.True(clamp.Bounds.Height > collapsedHeight + 60, $"expanded height {clamp.Bounds.Height} should grow well past collapsed {collapsedHeight}");
        Assert.True(TranscriptHeights.Instance.Estimate(userRow, 800)!.Value > collapsedEstimate + 60);
        Snapshot(window, $"convo-long-user-expanded-1200-{(dark ? "dark" : "light")}");
    }

    [AvaloniaFact]
    public void Expanding_a_long_user_message_pauses_transcript_following()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var longPrompt = string.Join('\n', Enumerable.Range(1, 16).Select(i => $"第 {i} 行长提问内容,用于验证展开时暂停跟随最新。"));
        var stores = Base("s-ncw-1");
        Session(stores, "s-ncw-1",
        [
            User("u1", longPrompt, minutesAgo: 2),
            Assistant("a1", 1, Text("好的。")),
        ]);

        var (_, shell, _) = Render(stores, 1200, dark: true);
        var view = shell.GetVisualDescendants().OfType<ConversationView>().Single();
        Assert.True(view.IsFollowing);

        var clamp = shell.GetVisualDescendants().OfType<NcwExpandableContent>().Single();
        clamp.IsExpanded = true;
        Dispatch();

        Assert.False(view.IsFollowing);
    }

    [AvaloniaFact]
    public void Expanded_group_members_show_a_left_rail_and_clear_it_when_collapsed()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var (_, shell, vm) = Render(ConversationScreenshotTests.Tools(), 1200, dark: true);
        var transcript = shell.GetVisualDescendants().OfType<TranscriptList>().Single().Inner;

        // 默认收起:没有成员容器带 groupMember 左轨
        Assert.DoesNotContain(transcript.GetVisualDescendants().OfType<ContentPresenter>(), p => p.Classes.Contains("groupMember"));

        ConversationFixtures.ExpandGroups(vm.Conversation);
        Dispatch();

        var rails = transcript.GetVisualDescendants().OfType<ContentPresenter>()
            .Where(p => p.Classes.Contains("groupMember"))
            .ToList();
        Assert.Equal(4, rails.Count);
        Assert.All(rails, r =>
        {
            Assert.Equal(1.5, r.BorderThickness.Left);
            Assert.True(r.Margin.Left > 0);
        });

        // 收起后成员移除,不再残留带 groupMember 的容器
        foreach (var header in vm.Conversation.Rows.OfType<IGroupHeaderRowViewModel>().ToList())
        {
            header.IsExpanded = false;
        }

        Dispatch();
        Assert.DoesNotContain(transcript.GetVisualDescendants().OfType<ContentPresenter>(), p => p.Classes.Contains("groupMember"));
    }

    [AvaloniaFact]
    public void Tool_and_approval_diff_lines_use_themed_add_and_remove_tint_classes()
    {
        NcwMotion.Apply(UiMotionLevel.Off);
        var (_, shell, vm) = Render(ConversationScreenshotTests.Tools(), 1200, dark: true);
        ConversationFixtures.ExpandGroups(vm.Conversation);
        Dispatch();

        var editTool = vm.Conversation.Rows.OfType<ToolRowViewModel>().Single(t => t.Row.CallId == "c2");
        editTool.IsExpanded = true;
        Dispatch();

        var toolCard = shell.GetVisualDescendants().OfType<ToolCard>().Single(c => ReferenceEquals(c.DataContext, editTool));
        var toolDiffs = toolCard.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("diffLine")).ToList();
        Assert.Contains(toolDiffs, b => b.Classes.Contains("add"));
        Assert.Contains(toolDiffs, b => b.Classes.Contains("remove"));

        var approvalCard = shell.GetVisualDescendants().OfType<InteractionCard>().Single();
        var approvalDiffs = approvalCard.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("diffLine")).ToList();
        Assert.Contains(approvalDiffs, b => b.Classes.Contains("add"));
    }

    [AvaloniaFact]
    public void Streaming_thinking_preview_uses_ticker_text_and_animates_new_lines_under_full_motion()
    {
        var clock = new ManualFrameClock();
        using var install = clock.Install();
        NcwMotion.Apply(UiMotionLevel.Full);
        var stores = ConversationScreenshotTests.Streaming();
        var (_, shell, vm) = Render(stores, 1200, dark: true);

        var thinking = vm.Conversation.Rows.OfType<ThinkingRowViewModel>().Last(t => t.IsStreaming);
        var ticker = shell.GetVisualDescendants().OfType<NcwTickerText>()
            .Single(t => Equals(t.StepKey, thinking.Key));
        Assert.True(ticker.AnimateUpdates);
        Assert.Equal("需要保证设备断开时状态是未知。", ticker.CurrentDisplayText);

        // 思考换到新的一行:触发上滚交叉淡入淡出
        Run(stores, "run-1", "s-ncw-1", v => v with
        {
            Thinking = v.Thinking.SetItem("a2", "需要保证设备断开时状态是未知。\n再检查工具权限与环境标识。"),
        });
        Dispatch();

        Assert.Equal("再检查工具权限与环境标识。", ticker.CurrentDisplayText);
        Assert.True(ticker.IsSwapAnimating);

        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            Dispatch(1);
        }

        Assert.False(ticker.IsSwapAnimating);
        Assert.Equal(220, NcwThinkingView.MaxBodyHeight);
    }

    [AvaloniaTheory]
    [InlineData(UiMotionLevel.Full, true, true)]
    [InlineData(UiMotionLevel.Reduced, true, false)]
    [InlineData(UiMotionLevel.Off, false, false)]
    public void Empty_session_starters_and_jump_button_follow_octopus_specs(UiMotionLevel level, bool borderFades, bool chipScales)
    {
        NcwMotion.Apply(level);
        var stores = Base("s-empty");
        Session(stores, "s-empty", []);
        var (_, shell, _) = Render(stores, 1200, dark: true);

        var box = shell.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("starterBox"));
        Assert.Equal(borderFades, box.Transitions?.OfType<BrushTransition>().Any(t => t.Property == Border.BorderBrushProperty) ?? false);

        var starter = shell.GetVisualDescendants().OfType<PlainButton>().First(b => b.Classes.Contains("starter"));
        Assert.Equal(chipScales, starter.Transitions?.OfType<TransformOperationsTransition>().Any() ?? false);

        var jump = shell.GetVisualDescendants().OfType<NcwButton>().Single(b => b.Name == "JumpButton");
        Assert.Equal(ControlSize.Small, jump.Size);
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Right, jump.HorizontalAlignment);

        // 空会话不再重复展示与输入框占位符重叠的 EmptySessionHint
        var emptyHint = Ncw.UI.Localization.NcwTexts.Get(Ncw.UI.Localization.NcwTextKind.EmptySessionHint);
        Assert.DoesNotContain(shell.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == emptyHint);

        // 侧边栏展开时输入框页脚设置齿轮隐藏,收起后露出
        var composer = shell.GetVisualDescendants().OfType<ComposerView>().Single(c => c.IsEffectivelyVisible);
        var footerSettings = composer.FindControl<PlainButton>("FooterSettingsButton")!;
        Assert.False(footerSettings.IsEffectivelyVisible);
        Assert.Contains(OperatingSystem.IsMacOS() ? "⌘K" : "Ctrl+K", composer.FindControl<TextBlock>("FooterShortcutText")!.Text);
    }

    [AvaloniaFact]
    public void Builtin_interactive_tools_show_friendly_localized_names()
    {
        Assert.Equal(Ncw.UI.Localization.NcwTexts.Get(Ncw.UI.Localization.NcwTextKind.ToolNameAskUser),
            Ncw.UI.Converters.ToolDisplayNameConverter.DisplayName("AskUserQuestion"));
        Assert.Equal(Ncw.UI.Localization.NcwTexts.Get(Ncw.UI.Localization.NcwTextKind.ToolNameExitPlan),
            Ncw.UI.Converters.ToolDisplayNameConverter.DisplayName("ExitPlanMode"));
        Assert.Equal("Bash", Ncw.UI.Converters.ToolDisplayNameConverter.DisplayName("Bash"));
    }
}
