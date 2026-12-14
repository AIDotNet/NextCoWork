using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Ncw.UI.Controls;

/// <summary>
/// 自绘标题栏发出来的「用户请求关闭窗口」。Windows / Linux 的关闭按钮本质上也是程序在调 <see cref="Window.Close"/>,
/// Avalonia 因此会把它标成程序化关闭;单独冒泡这个意图,窗口层才能把它和应用退出 / 系统关机区分开(docs/design/03 §11.2,issue #206)。
/// 没人接管时退回普通的 <see cref="Window.Close"/>。
/// </summary>
internal static class NcwUserCloseRequest
{
    public static readonly RoutedEvent<RoutedEventArgs> CloseRequestedEvent =
        RoutedEvent.Register<Window, RoutedEventArgs>("CloseRequested", RoutingStrategies.Bubble);

    public static void Raise(Control source)
    {
        if (TopLevel.GetTopLevel(source) is not Window window)
        {
            return;
        }

        var args = new RoutedEventArgs(CloseRequestedEvent, source);
        source.RaiseEvent(args);
        if (!args.Handled)
        {
            window.Close();
        }
    }
}
