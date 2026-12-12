using System.Windows.Interop;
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
/// 事件来源有两路，缺一不可：
/// <list type="number">
/// <item><see cref="SystemEvents"/> 负责"锁屏→解锁"（SessionUnlock）以及系统主动派发的
/// 恢复通知。挂在进程上，不依赖任何一个可能被丢掉的窗口。</item>
/// <item>一个 1×1 的自建消息窗口直接收 WM_POWERBROADCAST。必须自己收，因为
/// <see cref="SystemEvents"/> 只把 PBT_APMRESUMESUSPEND / PBT_APMRESUMECRITICAL 映射成
/// <see cref="PowerModes.Resume"/>，把 PBT_APMRESUMEAUTOMATIC 丢掉了——而定时唤醒、
/// 网卡唤醒、部分机器的合盖唤醒只发后者。<b>实测</b>：往 SystemEvents 的广播窗口投
/// 0x12 不会引发任何回调，投 0x07/0x06 才会。</item>
/// </list>
/// 两路都汇到 <see cref="Schedule"/>，由它合并同一轮的重复通知、并挡掉刚恢复完就跟着来的
/// 那一发。
///
/// <b>但通知本身也不可靠。</b>真机实测：新型待机（Modern Standby / S0ix）11:39:21 进、
/// 11:44:17 出，系统日志里 506/507 两条记录齐备，而本进程只收到 11:44:22 的 SessionUnlock，
/// 唤醒通知一条都没进来——那 5 分钟前台是安全锁屏，本进程的窗口在另一个桌面上，广播到不了。
/// 要是某天唤醒不需要解锁（定时唤醒、取消了唤醒密码、开着屏幕直接回来），就一条都没有。
///
/// 所以还有第三条路：<b>不看通知，看两只表</b>。每秒比对一次单调计时
/// <see cref="Environment.TickCount64"/> 和墙上时钟，正常间隔都是 1 秒上下；只要其中任一
/// 跳了 5 秒以上，就是进程被挂起过——睡过去又回来了，直接恢复。这条路跟通知、桌面、
/// 会话状态全都无关，是兜底。
/// <para>
/// 为什么非要两只表：<see cref="Environment.TickCount64"/> 在新型待机（S0ix）下照走，但
/// 传统 S3 里 CPU 是真停的，这个计数跨不跨睡眠取决于平台；墙上钟一定走过睡眠（它就是
/// RTC），但校时能往前跳一大截。取两者中较大的那个，任一只表失效都还有另一只兜着；
/// 校时误判的代价只是一次幂等重接，可以接受。
/// </para>
/// </remarks>
internal sealed class PowerRecovery : IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;

    private const int PBT_APMRESUMECRITICAL = 0x0006;

    private const int PBT_APMRESUMESUSPEND = 0x0007;

    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;

    /// <summary>WS_POPUP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE：不进 Alt+Tab、不抢焦点。</summary>
    private const int WS_POPUP = unchecked((int)0x80000000);

    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>
    /// 同一次唤醒里 0x12 与 0x07 常常只隔几毫秒，多半在派发之前就被 <see cref="_pending"/>
    /// 合掉了；但要是恢复已经跑完它们才到，就会白重建一次窗口。用这个时间窗挡掉。
    /// </summary>
    private const int SameResumeWindowMs = 2000;

    /// <summary>
    /// 时钟跳变阈值。看门狗每秒一跳，正常间隔远小于它；超过就是进程被挂起过。
    /// 取 5 秒是为了让一次偶发的 UI 卡顿（重建窗口、GC）不至于被误判成睡眠。
    /// </summary>
    private const int ClockGapMs = 5000;

    /// <summary>
    /// 心跳只在"像是卡了一下"的量级上起抑制作用的封顶值：间隔一旦到了 30 秒，无论心跳
    /// 多新都按睡过处理。因为后台线程在部分平台的睡眠/节流状态下仍可能被调度，那时心跳
    /// 是新的而 UI 确实停了几十秒——按卡顿放过就等于把唯一有效的兜底关掉了。而 UI 真卡
    /// 30 秒的场合，重接一次本来就是该做的事。
    /// </summary>
    private const int MaxStallMs = 30000;

    private readonly Dispatcher _dispatcher;

    private readonly Action _recover;

    /// <summary>合并开关：恢复时 PowerModeChanged 与 SessionSwitch 常常前后脚到达。</summary>
    private int _pending;

    /// <summary>上一次真正执行恢复的时刻，用于挡住同一轮唤醒的尾随通知。</summary>
    private long _lastRecoverAt;

    /// <summary>自建的 1×1 广播接收窗口。</summary>
    private HwndSource? _sink;

    /// <summary>时钟跳变看门狗。</summary>
    private DispatcherTimer? _watch;

    /// <summary>上一跳的单调计时（毫秒），与 <see cref="_watch"/> 配合量跳变。</summary>
    private long _lastTick;

    /// <summary>上一跳的墙上时钟（ticks）。第二只表，见 <see cref="OnWatchTick"/>。</summary>
    private long _lastWall;

    /// <summary>
    /// 线程池心跳：最近一次跳动时刻。用来分辨"整个进程被挂起"和"只是 UI 线程被拖住"——
    /// UI 卡死时线程池照样跳，这个数就是新的；真睡过去时它和 UI 一起停，才会变旧。
    /// </summary>
    private long _beat;

    private Timer? _beatTimer;

    /// <summary>已释放。置位后排队中的恢复不再执行——否则退出途中会把刚拆掉的钩子装回去。</summary>
    private volatile bool _disposed;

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

        _sink = new HwndSource(new HwndSourceParameters("WinTipsPowerSink")
        {
            WindowStyle = WS_POPUP,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            Width = 1,
            Height = 1,
            PositionX = -32000,
            PositionY = -32000
        });
        _sink.AddHook(WndProc);

        // 兜底看门狗：不依赖任何通知，只看时钟有没有跳过一大段。
        _lastTick = Environment.TickCount64;
        _lastWall = DateTime.UtcNow.Ticks;

        // 心跳跑在线程池上，不进 UI 队列：UI 线程被拖住时它照跳，用来区分"卡"和"睡"。
        _beat = Environment.TickCount64;
        _beatTimer = new Timer(_ => Volatile.Write(ref _beat, Environment.TickCount64), null, 1000, 1000);

        _watch = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _watch.Tick += OnWatchTick;
        _watch.Start();

        _subscribed = true;

        Diag.Write($"power recovery armed, sink=0x{_sink.Handle:X}");
    }

    /// <summary>每秒一跳，量两次之间的间隔；跳过一大段且心跳也停了，才说明睡过一觉。</summary>
    /// <remarks>
    /// 两只表取大的：单调计时在 S0ix 下照走，传统 S3 下未必；墙上钟一定走过睡眠，但会被
    /// 校时拨动。任一失效都还有另一只。首次触发时间隔同样是 1 秒，不会误判。
    /// 加上线程池心跳这一条，是为了把"进程被挂起"和"UI 线程被拖住"分开——后者不该恢复。
    /// </remarks>
    private void OnWatchTick(object? sender, EventArgs e)
    {
        long tickNow = Environment.TickCount64;
        long tickGap = tickNow - _lastTick;
        _lastTick = tickNow;

        long wallNow = DateTime.UtcNow.Ticks;
        long wallGap = (wallNow - _lastWall) / TimeSpan.TicksPerMillisecond;
        _lastWall = wallNow;

        // 校时把钟往回拨时 wallGap 是负数，取大就自然忽略掉了。
        long gap = Math.Max(tickGap, wallGap);
        if (gap < ClockGapMs) return;

        // 再问一句"是只有我这条线程停了，还是整个进程都停了"。线程池心跳还新，说明
        // 进程一直在跑，只是 UI 被某次重建/GC/背景抓取拖住了——那不是睡眠，不恢复。
        // 真睡过去时心跳和 UI 一起停，这里读到的会是同一个大间隔。
        // 但只在 MaxStallMs 以内信它：见该常量的说明。
        long beatAge = Environment.TickCount64 - Volatile.Read(ref _beat);
        if (beatAge < ClockGapMs && gap < MaxStallMs)
        {
            Diag.Write($"clock gap {gap / 1000.0:0.0}s ignored (ui stall, beat {beatAge / 1000.0:0.0}s)");
            return;
        }

        Schedule($"clock gap {gap / 1000.0:0.0}s");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_POWERBROADCAST) return IntPtr.Zero;

        // 记一行再判断：真机上通知可能根本不到，这一行是用来分辨"没收到"和"收到了没认"的。
        Diag.Write($"power broadcast 0x{wParam.ToInt32():X2}");

        // 只认"唤醒"。PBT_APMSUSPEND(0x04) 是进入睡眠的通知，那时做什么都晚。
        switch (wParam.ToInt32())
        {
            case PBT_APMRESUMEAUTOMATIC:
            case PBT_APMRESUMESUSPEND:
            case PBT_APMRESUMECRITICAL:
                Schedule($"power broadcast 0x{wParam.ToInt32():X2}");
                break;
        }

        return IntPtr.Zero;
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
        // 刚恢复完，同一轮唤醒的尾随通知（0x12 之后紧跟的 0x07）直接丢掉。
        // Schedule 会被 SystemEvents 的广播线程调到，_lastRecoverAt 却是在 UI 线程写的，
        // 所以按挥发读写来访问，不指望 x64 的对齐语义。
        if (Environment.TickCount64 - Volatile.Read(ref _lastRecoverAt) < SameResumeWindowMs) return;

        if (Interlocked.Exchange(ref _pending, 1) == 1) return;

        _dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            Interlocked.Exchange(ref _pending, 0);

            // 已经 Dispose 了就不再干活：退出途中排进来的这一发会把刚拆掉的钩子、
            // 刚关掉的 sink 窗口又建回去。
            if (_disposed) return;

            Volatile.Write(ref _lastRecoverAt, Environment.TickCount64);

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

        _disposed = true;

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        if (_watch is not null)
        {
            _watch.Stop();
            _watch.Tick -= OnWatchTick;
            _watch = null;
        }

        _beatTimer?.Dispose();
        _beatTimer = null;

        if (_sink is not null)
        {
            _sink.RemoveHook(WndProc);
            _sink.Dispose();
            _sink = null;
        }

        _subscribed = false;
    }
}
