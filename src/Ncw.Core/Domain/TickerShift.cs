namespace Ncw.Core.Domain;

/// <summary>
/// 实时 ticker(docs/design/03 §13)前后两份快照之间「上移了几行」。纯函数:客户端的视图模型和测试共用,视图只管动画。
/// 快照是按出现顺序排好的步骤 key(最新的在最后,最多 <see cref="MaxRows"/> 行);key 相同就是同一步在原地更新。
/// 来自 Octopus 的 <c>WorkTickerShift</c>,只是比较改成按 key(字符串)而不是对象引用,因为这里的行每次都重新派生。
/// </summary>
public static class TickerShift
{
    /// <summary>ticker 最多同时显示几行。</summary>
    public const int MaxRows = 5;

    /// <summary>
    /// 上移的行数(0 到 <c>previous.Count - 1</c>)。增长(1 → 2 → … → 5)和原地更新都是 0;
    /// 前面的步骤滑出去了就是滑出去的个数;乱序完成、整批被换掉时退回「前缀里有几个不在新快照里了」。
    /// 任一边为空都是 0(没有可上移的内容)。
    /// </summary>
    public static int Compute(IReadOnlyList<string> previous, IReadOnlyList<string> next)
    {
        if (previous.Count == 0 || next.Count == 0)
        {
            return 0;
        }

        // 1. 旧快照的后缀和新快照的前缀完全一致:恰好是上移了 shift 行
        for (var shift = 0; shift < previous.Count; shift++)
        {
            var overlap = Math.Min(previous.Count - shift, next.Count);
            var match = true;
            for (var i = 0; i < overlap; i++)
            {
                if (!string.Equals(previous[shift + i], next[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return shift;
            }
        }

        // 2. 乱序、或每一格都被换掉:数旧快照开头有几个已经不在新快照里
        var dropped = 0;
        foreach (var key in previous)
        {
            if (Contains(next, key))
            {
                break;
            }

            dropped++;
        }

        return dropped;
    }

    private static bool Contains(IReadOnlyList<string> keys, string key)
    {
        foreach (var candidate in keys)
        {
            if (string.Equals(candidate, key, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
