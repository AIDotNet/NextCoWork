using Ncw.Core.Domain;

namespace Ncw.Core.Tests;

public class TickerShiftTests
{
    [Theory]
    [InlineData("", "", 0)]
    [InlineData("", "a", 0)]
    [InlineData("a", "", 0)]
    [InlineData("a", "a", 0)] // 原地更新
    [InlineData("a", "a,b", 0)] // 增长 1 → 2
    [InlineData("a,b,c,d", "a,b,c,d,e", 0)] // 增长到 5
    [InlineData("a,b,c,d,e", "b,c,d,e,f", 1)] // 满了以后每来一个上移一行
    [InlineData("a,b,c,d,e", "c,d,e,f,g", 2)] // 一次来两个
    [InlineData("a,b,c,d,e", "e,f,g,h,i", 4)]
    [InlineData("a,b", "b,c,d", 1)] // 没满时也可能同时上移和增长
    [InlineData("a,b,c", "x,y,z", 3)] // 整批被换掉:全部滑出
    public void Computes_how_many_rows_slid_up(string previous, string next, int expected) =>
        Assert.Equal(expected, TickerShift.Compute(Keys(previous), Keys(next)));

    [Fact]
    public void Out_of_order_completion_does_not_count_as_a_shift()
    {
        // 顺序不变、只是状态变了(并行工具后发的先结束):key 序列相同,不上移
        Assert.Equal(0, TickerShift.Compute(Keys("a,b,c"), Keys("a,b,c")));
    }

    [Fact]
    public void Reordering_with_a_dropped_head_falls_back_to_counting_dropped_keys()
    {
        // 精确后缀对不上(b 之后的 c 没有跟在 b 后面),退回「开头有几个不在新快照里」:只有 a 不在了
        Assert.Equal(1, TickerShift.Compute(Keys("a,b,c"), Keys("b,x,y")));
    }

    [Fact]
    public void Keys_compare_by_value_not_by_reference()
    {
        // 行每次都重新派生,同一个 key 是不同的字符串实例
        var previous = new[] { new string("tools:call:1".AsSpan()), new string("tools:call:2".AsSpan()) };
        var next = new[] { new string("tools:call:2".AsSpan()), new string("tools:call:3".AsSpan()) };
        Assert.Equal(1, TickerShift.Compute(previous, next));
    }

    private static string[] Keys(string csv) => csv.Length == 0 ? [] : csv.Split(',');
}
