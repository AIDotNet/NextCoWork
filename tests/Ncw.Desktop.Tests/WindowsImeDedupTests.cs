namespace Ncw.Desktop.Tests;

/// <summary>Windows 中文输入法按 Shift 提交英文时的重复字符兜底状态机(issue #209)。</summary>
public sealed class WindowsImeDedupTests
{
    [Fact]
    public void Swallows_fallback_wm_char_after_shift_keyup_and_allows_subsequent_typing()
    {
        var state = new WindowsImeDedupState();
        long t = 1000;

        // 1. WM_IME_COMPOSITION(GCS_RESULTSTR = "mqtt") 放行给 Avalonia 提交一次
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeComposition, 0, (nint)WindowsImeDedupState.GcsResultStr, t, static () => "mqtt"));
        // 2. WM_IME_ENDCOMPOSITION 与 WM_KEYUP(VK_SHIFT) 照常放行
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeEndComposition, 0, 0, t + 1, static () => null));
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmKeyUp, WindowsImeDedupState.VkShift, 0, t + 2, static () => null));

        // 3. DefWindowProc 补发的 WM_CHAR('m','q','t','t') 全部吞掉
        foreach (var ch in "mqtt")
        {
            Assert.True(state.ProcessMessage(WindowsImeDedupState.WmChar, ch, 0, t + 3, static () => null));
        }

        // 4. 用户紧接着真的又敲了一个 'm':绝不误吞
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmChar, 'm', 0, t + 4, static () => null));
    }

    [Fact]
    public void Swallows_synchronous_wm_ime_char_from_defwindowproc_before_wm_char_is_posted()
    {
        var state = new WindowsImeDedupState();
        long t = 2000;

        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeComposition, 0, (nint)WindowsImeDedupState.GcsResultStr, t, static () => "你好"));
        Assert.True(state.ProcessMessage(WindowsImeDedupState.WmImeChar, '你', 0, t, static () => null));
        Assert.True(state.ProcessMessage(WindowsImeDedupState.WmImeChar, '好', 0, t, static () => null));

        // 缓冲已耗尽:后续独立 WM_IME_CHAR 放行
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeChar, '你', 0, t + 1, static () => null));
    }

    [Fact]
    public void Real_keydown_clears_unconsumed_buffer_so_normal_typing_is_never_dropped()
    {
        var state = new WindowsImeDedupState();
        long t = 3000;

        // 某些纯 TSF 输入法提交后不补发 WM_CHAR:紧接着用户按下真实键 'm'
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeComposition, 0, (nint)WindowsImeDedupState.GcsResultStr, t, static () => "mqtt"));
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmKeyDown, 'M', 0, t + 10, static () => null));
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmChar, 'm', 0, t + 10, static () => null));
    }

    [Fact]
    public void Expired_window_or_mismatched_character_passes_through()
    {
        var state = new WindowsImeDedupState();
        long t = 4000;

        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeComposition, 0, (nint)WindowsImeDedupState.GcsResultStr, t, static () => "ab"));
        // 字符不匹配:立刻清空并放行
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmChar, 'x', 0, t + 5, static () => null));
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmChar, 'a', 0, t + 6, static () => null));

        // 超出时间窗:放行
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeComposition, 0, (nint)WindowsImeDedupState.GcsResultStr, t + 100, static () => "ab"));
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmChar, 'a', 0, t + 100 + WindowsImeDedupState.WindowMs + 1, static () => null));
    }

    [Fact]
    public void Standalone_wm_ime_char_without_prior_composition_passes_through()
    {
        var state = new WindowsImeDedupState();
        Assert.False(state.ProcessMessage(WindowsImeDedupState.WmImeChar, '中', 0, 5000, static () => null));
    }
}
