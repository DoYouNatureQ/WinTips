using System.Windows;
using System.Windows.Media;

namespace WinTips.UI;

/// <summary>
/// 卡片窗口的"重建前收尾"。与主文件分开只为把这块新增逻辑集中在一处，
/// 类本身仍是同一个（<c>partial</c>）。
/// </summary>
public partial class OsdWindow
{
    /// <summary>
    /// 重建前把窗口停干净：计时器、预热订阅、在飞的退场动画全部掐掉，再交给 <c>Close()</c>。
    /// </summary>
    /// <remarks>
    /// 直接 Close() 不够。<see cref="OnClosed"/> 只清了置顶看守、背影跟踪、实时背景、
    /// 字体订阅和剪贴板监听，而下面这些东西还挂着：
    /// <list type="bullet">
    /// <item><c>_hideTimer</c>：到点会进 <c>HideAnimated()</c>，在已关闭的窗口上跑动画；</item>
    /// <item><c>_followTimer</c>：每拍会改 <c>Left/Top</c>，关掉的窗口上赋值会抛；</item>
    /// <item><c>_warmGuard</c> 与 <c>CompositionTarget.Rendering</c> 上的预热回调：一个还在
    /// 每帧被全局渲染事件叫醒，一个会在 500ms 后回来收尾。</item>
    /// </list>
    /// 平时恢复时卡片是隐藏的、这些都没在跑，所以看不出来；但唤醒瞬间卡片正显示或正在
    /// 退场时，它们会在窗口关闭之后继续触发，抛 <see cref="InvalidOperationException"/>。
    /// 全局兜底会把它记成一条日志并吞掉，那一次清理就等于没做。
    ///
    /// 顺带把 <c>_generation</c> 推进一格：已经在飞的退场动画的 Completed 回调会因此
    /// 直接作废，不会再回来改这个窗口的状态。
    /// </remarks>
    internal void ShutdownForRebuild()
    {
        _generation++;

        _hideTimer.Stop();
        _followTimer.Stop();

        if (_warmRendered is not null)
        {
            CompositionTarget.Rendering -= _warmRendered;
            _warmRendered = null;
        }

        if (_warmGuard is not null)
        {
            _warmGuard.Stop();
            _warmGuard = null;
        }

        // 把动画从属性上摘掉：否则 Close 之后这些动画仍持有窗口的属性引用。
        Root.BeginAnimation(UIElement.OpacityProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _visible = false;
        _hiding = false;

        // 卡片可能正显示：先藏起来，再销毁。Hide 本身不做动画。
        try { Hide(); }
        catch (InvalidOperationException) { }
    }
}
