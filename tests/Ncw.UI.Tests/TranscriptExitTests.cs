using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Ncw.Client.Stores;
using Ncw.UI.Controls;
using TKCode.Arc.Motion;

namespace Ncw.UI.Tests;

/// <summary>
/// 转录行的退场(docs/design/03 §13.11):<see cref="NcwTranscriptPanel"/> 把 <see cref="IRowExitPolicy"/> 同意的、在视口里的被移出行留作「离场行」,
/// 淡出 + 占位高度收到 0,下面的行跟着上移;到站后容器清理并回到池子。用 Arc 的 <see cref="ManualFrameClock"/> 确定性地停在中间帧断言。
/// </summary>
public class TranscriptExitTests : IDisposable
{
    private readonly ManualFrameClock _clock = new();
    private readonly IDisposable _install;

    public TranscriptExitTests()
    {
        NcwMotion.Apply(UiMotionLevel.Full);
        _install = _clock.Install();
    }

    public void Dispose()
    {
        _install.Dispose();
        NcwMotion.Apply(UiMotionLevel.Off);
    }

    private sealed record Block(string Name, double Height, bool Leaves = false);

    private sealed class Policy : IRowExitPolicy
    {
        public bool AnimatesExit(object item) => item is Block { Leaves: true };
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

    private static (Window Window, NcwTranscriptPanel Panel, ObservableCollection<Block> Items) Fixture()
    {
        var items = new ObservableCollection<Block>
        {
            new("a", 60), new("b", 80, Leaves: true), new("c", 60), new("d", 60, Leaves: true),
        };
        NcwTranscriptPanel? panel = null;
        var list = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => panel = new NcwTranscriptPanel { ExitPolicy = new Policy() }),
            ItemTemplate = new FuncDataTemplate<Block>((b, _) => new Border { Height = b?.Height ?? 0 }),
        };
        var scroller = new ScrollViewer { Content = list };
        var window = new Window { Width = 400, Height = 600, Content = scroller };
        window.Show();
        Pump();
        return (window, panel!, items);
    }

    private static Control ContainerOf(NcwTranscriptPanel panel, string name) =>
        panel.Children.Single(c => c.DataContext is Block b && b.Name == name && c.IsVisible);

    [AvaloniaFact]
    public void A_departing_row_fades_and_collapses_in_place_then_is_recycled()
    {
        var (window, panel, items) = Fixture();
        var b = ContainerOf(panel, "b");
        var c = ContainerOf(panel, "c");
        Assert.Equal(140, c.Bounds.Top, 1);

        items.RemoveAt(1);
        Pump();

        // 还在原位:占位没变、内容还在,下面的行没跳
        Assert.Equal(1, panel.DepartingCount);
        Assert.Same(b, ContainerOf(panel, "b"));
        Assert.False(b.IsHitTestVisible);
        Assert.Equal(140, c.Bounds.Top, 1);

        // 中间帧:变淡、下面的行往上走了一部分
        Advance(80);
        Assert.InRange(b.Opacity, 0.01, 0.99);
        Assert.InRange(c.Bounds.Top, 60.5, 139.5);

        // 到站:离场行清理掉,下面的行精确落在新位置
        Advance(1200);
        Assert.Equal(0, panel.DepartingCount);
        Assert.Equal(60, c.Bounds.Top, 1);
        Assert.DoesNotContain(panel.Children, ch => ch.IsVisible && ch.DataContext is Block { Name: "b" });
        Assert.Equal(1, b.Opacity);
        Assert.Null(b.Clip);
        window.Close();
    }

    [AvaloniaFact]
    public void Rows_the_policy_rejects_and_any_row_at_reduced_or_off_disappear_at_once()
    {
        var (window, panel, items) = Fixture();
        items.RemoveAt(0); // a:策略不同意
        Pump();
        Assert.Equal(0, panel.DepartingCount);
        Assert.Equal(0, ContainerOf(panel, "b").Bounds.Top, 1);

        foreach (var level in new[] { UiMotionLevel.Reduced, UiMotionLevel.Off })
        {
            NcwMotion.Apply(level);
            var leaving = items.First(i => i.Leaves);
            items.Remove(leaving);
            Pump();
            Assert.Equal(0, panel.DepartingCount);
        }

        window.Close();
    }

    [AvaloniaFact]
    public void Clearing_the_list_drops_departing_rows_immediately()
    {
        var (window, panel, items) = Fixture();
        items.RemoveAt(3); // d 开始退场
        Pump();
        Assert.Equal(1, panel.DepartingCount);

        // 切换会话:所有行被移出(这时不该还有上一个会话的行在淡出)
        while (items.Count > 0)
        {
            items.RemoveAt(items.Count - 1);
        }

        Pump();
        Assert.Equal(0, panel.DepartingCount);
        Assert.DoesNotContain(panel.Children, ch => ch.IsVisible);
        window.Close();
    }
}
