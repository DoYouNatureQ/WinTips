using System.Windows.Threading;
using Microsoft.Win32;

namespace WinTips.Core;

/// <summary>
/// 睡眠/休眠恢复、以及锁屏解锁之后，把三条按键链路和卡片窗口重新接一遍。
/// </summary>
/// <remarks>
/// WinTips 的所有捕获链路都是启动时一次性接好的，之后没有任何"重接"动作。而睡眠会
/// 把它们各自弄坏一次，症状却一模一样——"按键没反应了"，光看代码分不出断在哪一环：
/// <list type="bullet">
/// <item><b>低级键盘钩子</b>：系统对回调有时限（LowLevelHooksTimeout），恢复瞬间 UI 线程
/// 被唤醒风暴拖住超过那个时限，系统会把这个钩子直接摘掉。<b>而且不通知</b>：句柄还在，
/// <see cref="KeyboardHook.Installed"/> 照样是 true，只是再也不回调。</item>
/// <item><b>Raw Input</b>：恢复要重新枚举 HID 设备，内置键盘的注册在部分机型上会失效
/// （RegisterRawInputDevices 的效果只在设备插入时结算一次）。</item>
/// <item><b>锁定键基线</b>：<see cref="LockState"/> 只在启动时读过一次真实状态，之后全靠
/// 翻转推算。休眠期间不少机器的 EC 会按 BIOS 设置重设 NumLock，基线一错，之后弹出的每个
/// 开/关都是反的——看着像坏了，其实每条链路都活着。</item>
/// <item><b>卡片窗口</b>：分层窗口的合成表面挂在 DWM 上，驱动复位、DWM 重建之后可能整块
/// 失效：Show 成功、窗口也在，就是画不出东西。</item>
/// </list>
///
/// 所以这里不猜是哪一环，恢复时四件事一起做。四件都是幂等的，多做一次的成本是毫秒级。
///
/// 事件来源选 <see cref="SystemEvents"/> 而不是窗口的 WM_POWERBROADCAST：卡片窗口是按需
/// 创建、随时可能被 <see cref="OsdController.RebuildWindow"/> 丢掉的，消息钩子不能挂在
/// 一个寿命不确定的窗口上。SystemEvents 挂在进程上，到期由它自己派发。
/// </remarks>
internal sealed class PowerRecovery : IDisposable
{
    private readonly Dispatcher _dispatcher;

    private readonly Action _recover;

    /// <summary>合并开关：恢复时 PowerModeChanged 与 SessionSwitch 常常前后脚到达。</summary>
    private int _pending;

    private bool _subscribed;

    /// <param name="dispatcher">要落到哪个 UI 线程上重接（钩子必须装在消息泵所在线程）。</param>
    /// <param name="recover">重接动作，见 App.RecoverAfterResume。</param>
    public PowerRecovery(Dispatcher dispatcher, Action recover)
    {
        _dispatcher = dispatcher;
        _recover = recover;
    }

    public void Start()
    {
        if (_subscribed) return;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        // 合盖休眠走的是 PowerModeChanged；但"锁屏→解锁"这条路上它不一定来，
        // 解锁后钩子同样可能已经没了，所以两个都挂。
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _subscribed = true;

        Diag.Write("power recovery armed");
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Schedule("power resume");
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock) Schedule("session unlock");
    }

    /// <summary>
    /// 把重接排到 UI 线程的空闲时刻，并合并同一轮里的重复事件。
    /// </summary>
    /// <remarks>
    /// 不能在这里直接干：SystemEvents 在自己的广播线程上回调，而 SetWindowsHookEx 装出来的
    /// 钩子只对"装有消息泵的那个线程"有效，重装必须回到 UI 线程做。
    /// 也不能抢在 Resume 刚到的那个瞬间做：那时显卡、DWM、输入栈都还没就绪，重建出来的
    /// 窗口一样是坏的。ApplicationIdle 至少等这一轮系统消息消化完。
    /// </remarks>
    private void Schedule(string reason)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;

        _dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            Interlocked.Exchange(ref _pending, 0);

            Diag.Write($"recover begin ({reason})");
            try
            {
                _recover();
                Diag.Write("recover done");
            }
            catch (Exception ex)
            {
                // 重接失败不能让进程倒下：哪怕全失败了，原来的链路也可能还活着。
                Diag.Write($"recover failed: {ex}");
            }
        }));
    }

    public void Dispose()
    {
        if (!_subscribed) return;

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _subscribed = false;
    }
}
