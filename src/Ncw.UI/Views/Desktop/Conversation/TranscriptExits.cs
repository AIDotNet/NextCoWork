using Ncw.Client.ViewModels;
using Ncw.UI.Controls;

namespace Ncw.UI.Views.Desktop.Conversation;

/// <summary>
/// 转录里哪些行被移出时播放退场(<see cref="NcwTranscriptPanel"/> 用,docs/design/03 §13.11)。
/// 判断本身在视图模型里(<see cref="RowViewModel.LeavesWithMotion"/>:审批 / 提问处理完、用户确认删除),这里只是把它交给面板。
/// </summary>
public sealed class TranscriptExits : IRowExitPolicy
{
    public static TranscriptExits Instance { get; } = new();

    public bool AnimatesExit(object item) => item is RowViewModel { LeavesWithMotion: true };
}
