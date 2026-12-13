using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WinTips.Core;

internal sealed class PowerRecovery : IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;

    private const int PBT_APMRESUMECRITICAL = 0x0006;

    private const int PBT_APMRESUMESUSPEND = 0x0007;

    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;

    private const int WS_POPUP = unchecked((int)0x80000000);

    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int SameResumeWindowMs = 2000;

    private const int ClockGapMs = 5000;

    private const int MaxStallMs = 30000;

    private readonly Dispatcher _dispatcher;

    private readonly Action _recover;

    private int _pending;

    private long _lastRecoverAt;

    private HwndSource? _sink;

    private DispatcherTimer? _watch;

    private long _lastTick;

    private long _lastWall;

    private long _beat;

    private Timer? _beatTimer;

    private volatile bool _disposed;

    private bool _subscribed;

    public PowerRecovery(Dispatcher dispatcher, Action recover)
    {
        _dispatcher = dispatcher;
        _recover = recover;
    }

    public void Start()
    {
        if (_subscribed) return;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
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

        _lastTick = Environment.TickCount64;
        _lastWall = DateTime.UtcNow.Ticks;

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

    private void OnWatchTick(object? sender, EventArgs e)
    {
        long tickNow = Environment.TickCount64;
        long tickGap = tickNow - _lastTick;
        _lastTick = tickNow;

        long wallNow = DateTime.UtcNow.Ticks;
        long wallGap = (wallNow - _lastWall) / TimeSpan.TicksPerMillisecond;
        _lastWall = wallNow;

        long gap = Math.Max(tickGap, wallGap);
        if (gap < ClockGapMs) return;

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

        Diag.Write($"power broadcast 0x{wParam.ToInt32():X2}");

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

    private void Schedule(string reason)
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastRecoverAt) < SameResumeWindowMs) return;

        if (Interlocked.Exchange(ref _pending, 1) == 1) return;

        _dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            Interlocked.Exchange(ref _pending, 0);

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
