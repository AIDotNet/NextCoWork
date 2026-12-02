using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Ncw.Client.Stores;
using Ncw.Client.Transcript;
using Ncw.Client.ViewModels;
using Ncw.UI.Controls;
using TKCode.Arc.Motion;

namespace Ncw.UI.Tests;

/// <summary>
/// 实时 ticker 的动效(docs/design/03 §13.4)。同 <see cref="MotionTests"/>:Arc 的 <see cref="ManualFrameClock"/> 让动画只在 <c>Advance</c> 时走帧,
/// 所以能确定性地停在中间帧断言位置 / 透明度,再推进到终态断言精确。
/// </summary>
public class TickerMotionTests : IDisposable
{
    private const double RowHeight = 20;
    private const double Spacing = 1;

    private readonly ManualFrameClock _clock = new();
    private readonly IDisposable _install;

    public TickerMotionTests()
    {
        NcwMotion.Apply(UiMotionLevel.Full);
        _install = _clock.Install();
    }

    public void Dispose()
    {
        _install.Dispose();
        NcwMotion.Apply(UiMotionLevel.Off);
    }

    private static void Pump()
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private void Advance(int ms)
    {
        for (var elapsed = 0; elapsed < ms; elapsed += 16)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(Math.Min(16, ms - elapsed)));
            Pump();
        }
    }

    private static ToolRunStep Step(int n) => new($"call:c{n}", "Read", ToolKind.Read, $"/f{n}.cs", ToolRowStatus.Done, n);

    private static ToolRunSteps Steps(int from, int to) => new(Enumerable.Range(from, to - from + 1).Select(Step));

    /// <summary>一个固定 20px 高的行模板(不用真实的行模板,只验证视口自己的几何和透明度)。</summary>
    private static (Window Window, NcwWorkTicker Viewport, ToolRunTicker Ticker) Show(ToolRunSteps initial)
    {
        var ticker = new ToolRunTicker();
        ticker.Sync(initial);
        var viewport = new NcwWorkTicker { Spacing = Spacing, DataContext = ticker };
        viewport.DataTemplates.Add(new FuncDataTemplate<TickerLineViewModel>((line, _) => new TextBlock { Height = RowHeight, Text = line.DisplayTarget }, true));
        var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { viewport } } };
        window.Show();
        Pump();
        return (window, viewport, ticker);
    }

    private static readonly double[] RestingOpacities = [0.28, 0.40, 0.56, 0.76, 1.00];

    [AvaloniaFact]
    public void A_full_window_slides_up_through_the_middle_to_the_exact_resting_state()
    {
        var (_, viewport, ticker) = Show(Steps(1, 5));
        Assert.False(viewport.IsRunning);
        Assert.Equal(5 * RowHeight + 4 * Spacing, viewport.Bounds.Height, 3);

        ticker.Sync(Steps(2, 6)); // 第 6 步来了:整体上滑一行,第 1 步在顶部淡出
        Pump();

        Assert.True(viewport.IsRunning);
        Assert.True(viewport.RemainingShift > 0.9, $"刚开始还没滑多少:{viewport.RemainingShift}");
        Assert.True(viewport.IsExitVisible(0));
        var startOpacity = viewport.GetExitOpacity(0);
        Assert.Equal(RestingOpacities[0], startOpacity, 2); // 离场的是原来最上面一行:从它的静止透明度(0.28)开始淡出

        Advance(120); // 弹簧中间帧
        Assert.True(viewport.IsRunning);
        Assert.InRange(viewport.RemainingShift, 0.0, 0.99);
        Assert.InRange(viewport.GetExitOpacity(0), 0.0, startOpacity - 0.01); // 离场行在淡出
        // 槽位平时排在静止位置,位移里装的是「还差多远没滑完」:开始时是一整步(行还在原来低一格的地方),一路减到 0
        Assert.InRange(viewport.GetSlotOffsetY(0), 0.5, RowHeight + Spacing - 0.5);

        Advance(1000); // 落定:终态精确
        Assert.False(viewport.IsRunning);
        Assert.Equal(0.0, viewport.RemainingShift);
        Assert.False(viewport.IsExitVisible(0));
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(i * (RowHeight + Spacing), viewport.GetSlotOffsetY(i), 3);
            Assert.Equal(RestingOpacities[i], viewport.GetSlotOpacity(i), 3);
        }
    }

    [AvaloniaFact]
    public void Growth_changes_the_layout_height_in_one_step_and_only_animates_the_visuals()
    {
        var (_, viewport, ticker) = Show(Steps(1, 2));
        Assert.Equal(2 * RowHeight + Spacing, viewport.Bounds.Height, 3);

        ticker.Sync(Steps(1, 3)); // 增长 2 → 3,没有上移
        Pump();

        // 03 §13.4:高度不逐帧变——还没推进任何一帧,布局高度已经是 3 行;动画的只是新行的透明度
        Assert.Equal(3 * RowHeight + 2 * Spacing, viewport.Bounds.Height, 3);
        Assert.Equal(0.0, viewport.RemainingShift);
        Assert.True(viewport.GetSlotOpacity(2) < 1.0, "新行还没淡入完");

        Advance(1000);
        Assert.Equal(3 * RowHeight + 2 * Spacing, viewport.Bounds.Height, 3);
        Assert.Equal(1.0, viewport.GetSlotOpacity(2), 3);
        Assert.False(viewport.IsRunning);
    }

    [AvaloniaTheory]
    [InlineData(UiMotionLevel.Off)]
    [InlineData(UiMotionLevel.Reduced)]
    public void Reduced_and_off_levels_jump_to_the_final_state_without_a_slide(UiMotionLevel level)
    {
        var (_, viewport, ticker) = Show(Steps(1, 5));
        NcwMotion.Apply(level);
        Pump();

        ticker.Sync(Steps(2, 6));
        Pump();
        Advance(32);

        // 位置立即在终态,没有「上滑中」的中间帧
        Assert.False(viewport.IsRunning);
        Assert.Equal(0.0, viewport.RemainingShift);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(i * (RowHeight + Spacing), viewport.GetSlotOffsetY(i), 3);
        }
    }

    [AvaloniaFact]
    public void Leaving_the_visual_tree_stops_the_animation_and_releases_the_source()
    {
        var (window, viewport, ticker) = Show(Steps(1, 5));
        ticker.Sync(Steps(2, 6));
        Pump();
        Assert.True(viewport.IsRunning);

        window.Content = null; // 离开界面树(行被回收 / ticker 卸载)
        Pump();
        Advance(500);
        Assert.False(viewport.IsRunning);

        // 之后数据再变不会有人响应(没有悬挂的订阅)
        ticker.Sync(Steps(3, 7));
        Pump();
        Assert.False(viewport.IsRunning);
    }

    // ───────────────────────── 目标文字 ─────────────────────────

    private static (Window Window, NcwTickerText Text) ShowText(string text, string step, bool animate = true)
    {
        var control = new NcwTickerText { Text = text, StepKey = step, AnimateUpdates = animate, FontSize = 12, Foreground = Avalonia.Media.Brushes.White };
        var window = new Window { Width = 400, Height = 100, Content = new Border { Child = control } };
        window.Show();
        Pump();
        return (window, control);
    }

    [AvaloniaFact]
    public void Appending_to_the_same_step_reveals_the_new_tail_instead_of_rolling()
    {
        var (_, text) = ShowText("dotnet build", "s1");

        text.Text = "dotnet build NextCoWork.slnx"; // 流式追加:前缀不动
        Pump();

        Assert.True(text.IsRevealAnimating);
        Assert.False(text.IsSwapAnimating);
        Advance(400);
        Assert.False(text.IsTransitioning);
        Assert.Equal("dotnet build NextCoWork.slnx", text.CurrentDisplayText);
    }

    [AvaloniaFact]
    public void A_new_line_on_the_same_step_rolls_up_and_settles()
    {
        var (_, text) = ShowText("先看看现有实现", "s1");

        text.Text = "再决定改哪里"; // 不是延续:换行
        Pump();

        Assert.True(text.IsSwapAnimating);
        Assert.False(text.IsRevealAnimating);
        Advance(400);
        Assert.False(text.IsTransitioning);
        Assert.Equal("再决定改哪里", text.CurrentDisplayText);
    }

    [AvaloniaFact]
    public void A_different_step_snaps_without_any_transition()
    {
        var (_, text) = ShowText("a.cs", "s1");

        text.StepKey = "s2"; // 槽位被换成了另一步:直接落位,不做上滚
        text.Text = "b.cs";
        Pump();

        Assert.False(text.IsTransitioning);
        Assert.Equal("b.cs", text.CurrentDisplayText);
    }

    [AvaloniaFact]
    public void The_shimmer_only_runs_while_active_at_the_full_level()
    {
        var (_, text) = ShowText("dotnet test", "s1", animate: true);
        Advance(64);
        Assert.True(text.IsShimmering);

        text.AnimateUpdates = false; // 步骤结束了
        Pump();
        Assert.False(text.IsShimmering);

        text.AnimateUpdates = true;
        NcwMotion.Apply(UiMotionLevel.Reduced); // 减弱:没有扫光
        Pump();
        Assert.False(text.IsShimmering);
    }

    [AvaloniaFact]
    public void Reduced_level_swaps_with_a_short_fade_and_off_does_not_animate_at_all()
    {
        var (_, text) = ShowText("先看看现有实现", "s1");
        NcwMotion.Apply(UiMotionLevel.Reduced);
        Pump();
        text.Text = "再决定改哪里";
        Pump();
        Assert.True(text.IsSwapAnimating); // 只留短淡入淡出(没有位移,位移由完整级别才有)
        Advance(300);
        Assert.False(text.IsTransitioning);

        NcwMotion.Apply(UiMotionLevel.Off);
        Pump();
        text.Text = "又换了一行";
        Pump();
        Assert.False(text.IsTransitioning);
        Assert.Equal("又换了一行", text.CurrentDisplayText);
    }
}
