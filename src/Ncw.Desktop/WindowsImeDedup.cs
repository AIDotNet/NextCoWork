using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Ncw.Desktop;

/// <summary>
/// Windows 中文输入法按 Shift 提交英文时的重复字符兜底(issue #209,上游 AvaloniaUI/Avalonia #20036):
/// <para>
/// Avalonia 12.2.1 的 <c>WindowImpl.AppWndProc</c> 在 <c>WM_IME_COMPOSITION(GCS_RESULTSTR)</c> 里已通过
/// <c>Imm32InputMethod.HandleComposition</c> 提交过一次文本并设 <c>_ignoreWmChar = true</c>,但随后仍把同一条消息
/// 透传给 <c>DefWindowProc</c>,后者按 <c>GCS_RESULTSTR</c> 补发 <c>WM_IME_CHAR</c> → <c>WM_CHAR</c>。
/// 按 Shift 切中英文提交时,<c>WM_KEYUP(VK_SHIFT)</c> 会先于投递出来的 <c>WM_CHAR</c> 到达并把 <c>_ignoreWmChar</c> 清回 false,
/// 导致每个字符被再次插入(例如输入 <c>mqtt</c> 按 Shift 变成 <c>mqttmqtt</c>)。
/// </para>
/// <para>
/// 这里给每个 Windows 窗口挂一个 <see cref="Win32Properties.AddWndProcHookCallback"/>:记录每次
/// <c>WM_IME_COMPOSITION(GCS_RESULTSTR)</c> 即将提交的精确 UTF-16 串,只吞掉紧随其后、逐字符精确匹配的补发
/// <c>WM_IME_CHAR</c> / <c>WM_CHAR</c>;一旦收到下一次真实按键(<c>WM_KEYDOWN</c>)、新组字、字符不匹配或超过时间窗立刻清空,绝不误吞正常输入。
/// </para>
/// </summary>
public static unsafe partial class WindowsImeDedup
{
    private static readonly ConditionalWeakTable<Window, Win32Properties.CustomWndProcHookCallback> s_hooks = [];
    private static bool s_installed;

    /// <summary>在 Windows 上为所有打开的窗口自动挂上防重复钩子;其他平台无操作。</summary>
    public static void Install()
    {
        if (!OperatingSystem.IsWindows() || s_installed)
        {
            return;
        }

        s_installed = true;
        Control.LoadedEvent.AddClassHandler<Window>(static (window, _) => Attach(window));
    }

    /// <summary>给单个窗口挂上钩子(幂等),窗口关闭时摘掉。</summary>
    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsWindows() || s_hooks.TryGetValue(window, out _))
        {
            return;
        }

        var state = new WindowsImeDedupState();
        Win32Properties.CustomWndProcHookCallback callback = (nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled) =>
        {
            if (state.ProcessMessage(msg, wParam, lParam, Environment.TickCount64, () => ReadResultString(hWnd)))
            {
                handled = true;
                return 0;
            }

            return 0;
        };

        s_hooks.Add(window, callback);
        Win32Properties.AddWndProcHookCallback(window, callback);
        window.Closed += OnClosed;

        void OnClosed(object? sender, EventArgs e)
        {
            window.Closed -= OnClosed;
            Win32Properties.RemoveWndProcHookCallback(window, callback);
            s_hooks.Remove(window);
        }
    }

    private static string? ReadResultString(nint hWnd)
    {
        var himc = ImmGetContext(hWnd);
        if (himc == 0)
        {
            return null;
        }

        try
        {
            var bytes = ImmGetCompositionStringW(himc, WindowsImeDedupState.GcsResultStr, null, 0);
            if (bytes <= 0)
            {
                return null;
            }

            var chars = bytes / sizeof(char);
            var buffer = new char[chars];
            fixed (char* ptr = buffer)
            {
                var read = ImmGetCompositionStringW(himc, WindowsImeDedupState.GcsResultStr, ptr, (uint)bytes);
                return read > 0 ? new string(buffer, 0, Math.Min(chars, read / sizeof(char))) : null;
            }
        }
        finally
        {
            _ = ImmReleaseContext(hWnd, himc);
        }
    }

    [LibraryImport("imm32.dll")]
    private static partial nint ImmGetContext(nint hWnd);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmReleaseContext(nint hWnd, nint himc);

    [LibraryImport("imm32.dll")]
    private static partial int ImmGetCompositionStringW(nint himc, uint dwIndex, void* lpBuf, uint dwBufLen);
}

/// <summary>纯状态机,无平台依赖(可在 macOS / Linux / Windows 上直接跑单测)。</summary>
internal sealed class WindowsImeDedupState
{
    public const uint WmKeyDown = 0x0100;
    public const uint WmKeyUp = 0x0101;
    public const uint WmChar = 0x0102;
    public const uint WmImeStartComposition = 0x010D;
    public const uint WmImeEndComposition = 0x010E;
    public const uint WmImeComposition = 0x010F;
    public const uint WmImeChar = 0x0286;
    public const uint GcsResultStr = 0x0800;

    public const int VkShift = 0x10;
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkProcessKey = 0xE5;

    /// <summary>允许吞掉补发字符的最大时间窗(毫秒):正常消息队列在同一轮 / 几毫秒内就到,250 ms 足够兜住高负载抖动。</summary>
    public const long WindowMs = 250;

    private string? _pending;
    private int _cursor;
    private long _deadlineMs;

    /// <summary>返回 true 表示该条消息是 <c>GCS_RESULTSTR</c> 之后的重复补发字符,应直接吞掉。</summary>
    public bool ProcessMessage(uint msg, nint wParam, nint lParam, long nowMs, Func<string?> readResultString)
    {
        switch (msg)
        {
            case WmImeStartComposition:
                Clear();
                return false;

            case WmImeComposition:
                if (((long)lParam & GcsResultStr) != 0)
                {
                    var committed = readResultString();
                    if (!string.IsNullOrEmpty(committed))
                    {
                        _pending = _pending is not null && nowMs <= _deadlineMs && _cursor < _pending.Length
                            ? _pending[_cursor..] + committed
                            : committed;
                        _cursor = 0;
                        _deadlineMs = nowMs + WindowMs;
                    }
                }

                // 不吞 WM_IME_COMPOSITION 本身:让 Avalonia 的 Imm32InputMethod 正常提交这一次文本
                return false;

            case WmImeChar:
            case WmChar:
                if (_pending is null || nowMs > _deadlineMs || _cursor >= _pending.Length)
                {
                    Clear();
                    return false;
                }

                var ch = (char)((long)wParam & 0xFFFF);
                if (ch == _pending[_cursor])
                {
                    _cursor++;
                    if (_cursor >= _pending.Length)
                    {
                        Clear();
                    }

                    return true;
                }

                Clear();
                return false;

            case WmKeyDown:
                var vk = (int)((long)wParam & 0xFFFF);
                if (vk is not (VkShift or VkLShift or VkRShift or VkProcessKey))
                {
                    Clear();
                }

                return false;

            default:
                return false;
        }
    }

    private void Clear()
    {
        _pending = null;
        _cursor = 0;
        _deadlineMs = 0;
    }
}
