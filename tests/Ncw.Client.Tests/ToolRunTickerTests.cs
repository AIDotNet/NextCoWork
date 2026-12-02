using Ncw.Client.Transcript;
using Ncw.Client.ViewModels;

namespace Ncw.Client.Tests;

/// <summary>实时 ticker 的数据源与行视图模型(docs/design/03 §13)。</summary>
public class ToolRunTickerTests
{
    private static ToolRunStep Step(int n, ToolRowStatus status = ToolRowStatus.Running) =>
        new($"call:c{n}", "Read", ToolKind.Read, $"/f{n}.cs", status, n);

    private static ToolRunSteps Steps(int from, int to, ToolRowStatus last = ToolRowStatus.Running) =>
        new(Enumerable.Range(from, to - from + 1).Select(n => Step(n, n == to ? last : ToolRowStatus.Done)));

    private static TickerLineViewModel Line(ITickerSource source, int i) => (TickerLineViewModel)source.GetLine(i);

    private static TickerLineViewModel Exit(ITickerSource source, int i) => (TickerLineViewModel)source.GetExit(i);

    [Fact]
    public void The_first_sync_only_places_the_rows_without_an_update()
    {
        var ticker = new ToolRunTicker();
        var updates = new List<(int Shift, int Count)>();
        ticker.Updated += (shift, count) => updates.Add((shift, count));

        ticker.Sync(Steps(1, 3));

        Assert.Empty(updates);
        Assert.Equal(3, ticker.VisibleCount);
        Assert.Equal(["call:c1", "call:c2", "call:c3"], Enumerable.Range(0, 3).Select(i => Line(ticker, i).StepKey));
        Assert.False(Line(ticker, 3).IsVisible);
    }

    [Fact]
    public void Growth_reports_no_shift_and_the_new_count()
    {
        var ticker = new ToolRunTicker();
        var updates = new List<(int Shift, int Count)>();
        ticker.Sync(Steps(1, 1));
        ticker.Updated += (shift, count) => updates.Add((shift, count));

        ticker.Sync(Steps(1, 2));
        ticker.Sync(Steps(1, 3));

        Assert.Equal([(0, 2), (0, 3)], updates);
    }

    [Fact]
    public void An_in_place_update_changes_the_row_without_reporting_a_shift()
    {
        var ticker = new ToolRunTicker();
        var updates = new List<(int Shift, int Count)>();
        ticker.Sync(Steps(1, 3));
        ticker.Updated += (shift, count) => updates.Add((shift, count));
        var running = Line(ticker, 2);
        Assert.True(running.IsRunning);

        ticker.Sync(Steps(1, 3, ToolRowStatus.Done)); // 最后一步结束了

        Assert.Empty(updates);
        Assert.Same(running, Line(ticker, 2)); // 槽位对象不变,原地改
        Assert.True(running.IsDone);
        Assert.False(running.IsRunning);
    }

    [Fact]
    public void A_full_window_slides_up_and_the_dropped_row_moves_to_the_exit_slot()
    {
        var ticker = new ToolRunTicker();
        var updates = new List<(int Shift, int Count)>();
        ticker.Sync(Steps(1, 5));
        ticker.Updated += (shift, count) => updates.Add((shift, count));

        ticker.Sync(Steps(2, 6)); // 第 6 步来了,第 1 步滑出

        Assert.Equal([(1, 5)], updates);
        Assert.Equal(["call:c2", "call:c3", "call:c4", "call:c5", "call:c6"], Enumerable.Range(0, 5).Select(i => Line(ticker, i).StepKey));
        Assert.True(Exit(ticker, 0).IsVisible);
        Assert.Equal("call:c1", Exit(ticker, 0).StepKey);
        Assert.Equal("/f1.cs", Exit(ticker, 0).Target);

        ticker.Sync(Steps(4, 8)); // 一次来两步,再滑出两行:离得最近的在最前
        Assert.Equal([(1, 5), (2, 5)], updates);
        Assert.Equal(["call:c3", "call:c2", "call:c1"], Enumerable.Range(0, 3).Select(i => Exit(ticker, i).StepKey));

        ticker.ClearExiting();
        Assert.All(Enumerable.Range(0, 5), i => Assert.False(Exit(ticker, i).IsVisible));
    }

    [Fact]
    public void More_than_five_steps_only_show_the_latest_five()
    {
        var ticker = new ToolRunTicker();
        ticker.Sync(new ToolRunSteps(Enumerable.Range(1, 7).Select(n => Step(n, ToolRowStatus.Done))));

        Assert.Equal(5, ticker.VisibleCount);
        Assert.Equal("call:c3", Line(ticker, 0).StepKey);
        Assert.Equal("call:c7", Line(ticker, 4).StepKey);
    }

    [Fact]
    public void An_unknown_step_after_a_disconnect_neither_spins_nor_counts_as_done()
    {
        var ticker = new ToolRunTicker();
        ticker.Sync(new ToolRunSteps([Step(1, ToolRowStatus.Done), Step(2, ToolRowStatus.Unknown)]));

        var line = Line(ticker, 1);
        Assert.False(line.IsRunning);
        Assert.False(line.IsDone);
        Assert.False(line.IsFailed);
    }

    private static ToolRunGroupRow GroupRow(ToolRunSteps steps, bool live) =>
        new("tools:call:c1", steps.Count, steps.Count, steps.Count, 0, 0, 0, 0, 0, 0, 0, null, steps, live);

    [Fact]
    public void The_group_row_only_exposes_a_ticker_while_live_and_collapsed()
    {
        var steps = Steps(1, 3);
        var row = new ToolRunGroupRowViewModel(GroupRow(steps, live: false), expanded: false, (_, _) => { });
        Assert.Null(row.Ticker);

        Assert.True(row.Update(GroupRow(steps, live: true)));
        var ticker = row.Ticker;
        Assert.NotNull(ticker);
        Assert.Equal(3, ticker.VisibleCount);
        Assert.Same(ticker, row.Ticker); // 同一个对象,不会每次重建

        row.IsExpanded = true; // 展开后看完整步骤列表,卸载 ticker
        Assert.Null(row.Ticker);
        row.IsExpanded = false;
        Assert.Same(ticker, row.Ticker); // 收起后同一个数据源回来,已经同步到最新

        Assert.True(row.Update(GroupRow(steps, live: false))); // 这一串封口了
        Assert.Null(row.Ticker);
    }

    [Fact]
    public void The_group_row_keeps_the_ticker_in_sync_as_the_row_updates()
    {
        var row = new ToolRunGroupRowViewModel(GroupRow(Steps(1, 5), live: true), expanded: false, (_, _) => { });
        var ticker = row.Ticker!;
        var updates = new List<(int Shift, int Count)>();
        ticker.Updated += (shift, count) => updates.Add((shift, count));

        row.Update(GroupRow(Steps(2, 6), live: true));

        Assert.Equal([(1, 5)], updates);
        Assert.Equal("call:c6", Line(ticker, 4).StepKey);
    }

    [Fact]
    public void Tool_run_steps_compare_by_value()
    {
        Assert.Equal(Steps(1, 3), Steps(1, 3));
        Assert.Equal(Steps(1, 3).GetHashCode(), Steps(1, 3).GetHashCode());
        Assert.NotEqual(Steps(1, 3), Steps(1, 3, ToolRowStatus.Done));
        Assert.NotEqual(Steps(1, 3), Steps(2, 4));
    }
}
