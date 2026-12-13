using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WinTips.Core;
using WinTips.UI;

namespace WinTips;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private KeyboardHook? _hook;
    private KeyStateWatcher? _poll;
    private RawInputWatcher? _raw;
    private OsdController? _osd;
    private InputStateWatcher? _input;
    private ForegroundWatcher? _focus;
    private PowerRecovery? _recovery;
    private TrayService? _tray;
    private SettingsWindow? _settings;

    /// <summary>
    /// 调试开关：设 WINTIPS_NO_HOOK=1 时根本不装低级钩子。目的是能单独验证"没有钩子时
    /// Raw Input 是否自足"——提权的管理员窗口前台时，钩子本来就等于不存在，这个开关能在
    /// 普通窗口上把同样的处境复现出来。恢复时也要认它，否则重接会把钩子偷偷装回来。
    /// </summary>
    private readonly bool _hookDisabled = Environment.GetEnvironmentVariable("WINTIPS_NO_HOOK") == "1";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (Environment.GetEnvironmentVariable("WINTIPS_GPU") != "1")
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            LogException(args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogException(args.ExceptionObject as Exception
                         ?? new Exception(args.ExceptionObject?.ToString() ?? "unknown"), fatal: true);
        };

        _mutex = new Mutex(true, @"Local\WinTips.SingleInstance", out bool createdNew);
        _ownsMutex = createdNew;

        var settings = AppSettings.Load();
        Loc.Apply(Loc.Parse(settings.Language));
        AppFont.Apply(settings.UiFont);

        if (!createdNew)
        {
            new NoticeWindow(Loc.T("NoticeRunningTitle"), Loc.T("NoticeRunningMessage")).ShowDialog();
            Shutdown();
            return;
        }

        settings.LaunchAtStartup = StartupManager.IsEnabled();

        // 启动时借前台线程的输入队列读一次锁定键基线。之后状态全部靠"按下即翻转"，
        // 不再读 GetKeyState——那个镜像对没有焦点的线程根本不更新。
        LockState.Initialize();

        _osd = new OsdController();
        _input = new InputStateWatcher();
        _focus = new ForegroundWatcher();
        // 按键监听每读到一份可用状态就喂给焦点监听当基准：语言只会因为按键或焦点
        // 切换而变，两条路都记下来，焦点基准才不会陈旧。
        _input.Sampled += s => _focus.Observe(s);
        _input.LanguageChanged += hkl => _osd!.OnLanguageChanged(hkl);
        _input.ImeModeChanged += native => _osd!.OnImeModeChanged(native);
        _focus.InputStateRestored += (now, before) => _osd!.OnInputStateRestored(now, before);
        _hook = new KeyboardHook();

        // 三条捕获路径统一走 LockState.Toggle：谁先到谁翻转，后到的由去重挡掉。
        // 不读 GetKeyState 取状态——那个镜像会卡住，连按四次读回同一个值。
        // 传进去的是按键发生的时刻，不是处理时刻：UI 线程被抓背景拖住时，同一次按下
        // 在两条路径上的处理时刻能差几百毫秒，比处理时刻就会翻两遍。
        _hook.ToggleChanged += (k, at) =>
        {
            if (LockState.Toggle(k, at, out bool on)) _osd!.OnLockToggled(k, on);
        };
        _hook.Pressed += (k, at) => { if (LockState.Accept(k, at)) _osd!.OnInsertPressed(k); };
        _hook.ClipboardPressed += k => _osd!.OnClipboardPressed(k);
        _hook.SwitchKeyDown += s => _input!.Touch(s);
        // Shift 单独按下并抬起：第三方输入法的中英切换动作。读数不规范的输入法
        // （不把内部状态同步进 IMM32 转换模式）靠它推断翻面，见 InputStateWatcher。
        _hook.SoloShiftReleased += () => _input!.OnSoloShift();

        // 调试用：设 WINTIPS_NO_HOOK=1 就不装低级钩子（见 _hookDisabled 的注释）。
        if (!_hookDisabled)
            _hook.Install();

        // 低级钩子在前台是提权窗口时会被 UIPI 掐断，系统干脆不回调。两条兜底并着上：
        //   Raw Input —— 走设备栈，跟完整性级别无关，是这里的主力；
        //   轮询     —— 万一 Raw Input 被设备/驱动层挡掉（远控、虚拟键盘），它还能兜。
        // 去重与状态翻转都在 LockState 里，三条路径不会各说各话。
        _poll = new KeyStateWatcher();
        _poll.ToggleChanged += (k, on) => _osd!.OnLockToggled(k, on);
        _poll.Pressed += k => _osd!.OnInsertPressed(k);
        // 前台是提权/受保护进程时钩子收不到按键，粘贴不动剪贴板、没有监听可兜，
        // 由轮询识别 Ctrl+C/V/X、Shift+Delete 补上提示；与钩子的重合由 LockState 去重。
        _poll.ClipboardPressed += k => _osd!.OnClipboardPressed(k);
        _poll.Start();

        _raw = new RawInputWatcher();
        _raw.ToggleChanged += (k, on) => _osd!.OnLockToggled(k, on);
        _raw.Pressed += k => _osd!.OnInsertPressed(k);

        // Raw Input 能用 E0 前缀分清小键盘 0 和真 Insert，GetAsyncKeyState 分不清
        // （Num Lock 关闭时小键盘 0 的虚拟键就是 VK_INSERT）。它注册成功后，轮询对
        // Insert 就别再插话；注册失败时这个委托返回 false，轮询照旧兜底。
        _poll.InsertCoveredByRawInput = () => _raw!.Registered;

        _raw.Start();

        _focus.Start();

        // 睡眠/休眠/解锁之后把上面这套链路重接一遍。三条捕获路径都在启动时接好一次，
        // 之后没有任何重接动作——睡眠恰恰会把它们各自弄坏一次（系统静默摘钩子、HID 重新
        // 枚举让 Raw Input 失效、EC 复位改掉 NumLock 让基线错位），症状却都是"按键没反应"。
        // 见 PowerRecovery 的注释。
        _recovery = new PowerRecovery(Dispatcher, RecoverAfterResume);
        _recovery.Start();

        _tray = new TrayService(ShowSettings, Shutdown, (k, s) => _osd.ShowTest(k, s));

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // 空闲内存收缩：UI 上没有任何窗口/卡片、闲满一个周期就 GC + 清工作集。
        // 设置页关闭（重 UI 峰值刚落地）时额外补一次即时收缩。卡片的剪贴板合并
        // 窗口期（还没显示但即将显示）由 OsdController.IsBusyShowing 单独覆盖。
        MemoryTrim.Start(Dispatcher, () =>
            _settings is not null ||
            _osd.IsBusyShowing ||
            Current.Windows.OfType<Window>().Any(w => w.IsVisible));

        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            _osd?.PreWarm();

            if (e.Args.Length > 0 && e.Args[0] == "--test")
            {
                RunTest(e.Args.Skip(1).ToArray());
                return;
            }

            if (e.Args.Contains("--settings")) ShowSettings();

            ShowWelcomeIfFirstRun(settings);

            // 独立版新版本检查：延迟 30 秒后台查 GitHub Releases，失败静默。
            // Store 打包版与用户关闭开关时内部会自行跳过。
            UpdateChecker.StartBackgroundCheck();
        }));
    }

    /// <summary>
    /// 睡醒之后的重接：四件事一起做，不猜是哪一环断了。
    /// </summary>
    /// <remarks>
    /// 四件都是幂等的，多做一次的成本是毫秒级；而漏做一件的后果都是"按键没反应"，
    /// 现场分不出来。执行时机由 <see cref="PowerRecovery"/> 决定（UI 线程 + 应用空闲）。
    /// </remarks>
    private void RecoverAfterResume()
    {
        // 1) 低级钩子：系统摘钩子不通知，Installed 仍是 true，只能重建。
        //    WINTIPS_NO_HOOK 调试开关下不重装，见 Reinstall 的参数说明。
        _hook?.Reinstall(install: !_hookDisabled);

        // 2) Raw Input：HID 重新枚举后原来的注册可能不再投递，换接收窗口重注册。
        _raw?.Restart();

        // 3) 锁定键基线：睡眠期间 NumLock/CapsLock 可能被固件或锁屏上的操作改掉，
        //    不重读的话之后每张卡片显示的开/关都是反的。
        LockState.Resync();

        // 4) 卡片窗口：分层表面可能已经失效（画不出内容），丢掉重建成一个新的。
        _osd?.RebuildWindow();

        // 重建后立刻热一次：否则恢复后的第一张卡片要现场等首帧渲染，看起来像慢半拍。
        try { _osd?.PreWarm(); }
        catch (Exception ex) { LogException(ex); }
    }

    private void ShowWelcomeIfFirstRun(AppSettings settings)
    {
        if (settings.WelcomeShown) return;

        settings.WelcomeShown = true;
        settings.Save();

        try { _osd?.ShowWelcome(); }
        catch (Exception ex) { LogException(ex); }
    }

    private static void LogException(Exception ex, bool fatal = false)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(AppSettings.LogPath)!);
            string tag = fatal ? "FATAL: " : "";
            System.IO.File.AppendAllText(AppSettings.LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {tag}{ex}\n\n");
        }
        catch { }
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General
            or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle))
            return;

        try { Current?.Dispatcher.BeginInvoke(new Action(ThemeHelper.RaiseChanged)); }
        catch {  }
    }

    private void RunTest(string[] args)
    {
        if (args.Length >= 1 && args[0].Equals("menu", StringComparison.OrdinalIgnoreCase))
        {
            _tray?.ShowMenuAtCursor();
            return;
        }

        if (args.Length >= 1 && TipInfo.TryParseKind(args[0], out var kind))
        {
            bool? state = args.Length >= 2
                ? args[1] switch { "on" => true, "off" => false, _ => (bool?)null }
                : null;
            double hold = args.Length >= 3 && double.TryParse(args[2], out var h) ? h : 0;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                _osd!.ShowTest(kind, state, hold > 0 ? hold : null)));
        }
    }

    private void ShowSettings()
    {
        if (_settings != null) { _settings.Activate(); return; }
        _settings = new SettingsWindow(
            (k, s) => _osd!.ShowTest(k, s),
            s => _osd!.PreviewSize(s),
            s => _osd!.PreviewAppearance(s));
        _settings.Closed += (_, _) =>
        {
            _settings = null;
            MemoryTrim.TrimSoon(Dispatcher);
        };
        _settings.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _recovery?.Dispose();
        AppSettings.FlushPendingSave();
        _hook?.Dispose();
        _poll?.Dispose();
        _raw?.Dispose();
        _input?.Dispose();
        _focus?.Dispose();
        _tray?.Dispose();
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
