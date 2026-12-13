using System.Windows.Threading;
using WinTips.Native;

namespace WinTips.Core;

internal sealed class OsdController
{
    private readonly DispatcherTimer _clipPending = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private TipKind _clipPendingKind;

    private const int ClipMergeMs = 250;
    private long _lastShowTick;

    private UI.OsdWindow? _window;

    public OsdController()
    {
        _clipPending.Tick += (_, _) => _clipPending.Stop();
    }

    private UI.OsdWindow Window
    {
        get
        {
            if (_window == null)
            {
                _window = new UI.OsdWindow();
                _window.ClipboardUpdated += OnClipboardUpdated;
            }
            return _window;
        }
    }

    public void PreWarm() => Window.PreWarm();

    /// <summary>
    /// 丢掉当前卡片窗口，下一张提示重新建一个。睡眠恢复后调用，见 <see cref="PowerRecovery"/>。
    /// </summary>
    /// <remarks>
    /// 卡片是分层窗口（AllowsTransparency + WS_EX_LAYERED），合成表面挂在 DWM 上。显卡驱动
    /// 复位（TDR）、DWM 重建、显示拓扑变化之后这块表面可能整块失效：窗口还在、Show 也返回
    /// 成功，就是画不出内容——现场表现和"根本没弹"完全一样，日志里还全是正常的 show 行。
    /// 窗口只是一次性对象，重建的代价是下一张卡片多一帧，比留着一个可能永远画不出东西的
    /// 窗口划算。
    /// </remarks>
    public void RebuildWindow()
    {
        // 剪贴板合并窗口期也停掉：否则它会在 800ms 后拿一张刚关掉的窗口去显示。
        // 代价是这一次"复制/剪切"的提示会被吞掉——按下与剪贴板真正更新之间正好睡了觉，
        // 属于极端情形；写一行日志让它可见，而不是悄悄消失。
        if (_clipPending.IsEnabled) Diag.Write("clip intent dropped by rebuild");
        _clipPending.Stop();

        var window = _window;
        _window = null;
        if (window is null) return;

        window.ClipboardUpdated -= OnClipboardUpdated;

        // 先把窗口自身的计时器、预热订阅、在飞的动画停掉再销毁。恢复常常发生在
        // "卡片正显示/正退场"的时刻，直接 Close() 会留下还在触发的回调，
        // 它们在已关闭的窗口上改 Left/Top 或跑动画，抛 InvalidOperationException。
        try { window.ShutdownForRebuild(); }
        catch (Exception ex) { Diag.Write($"osd rebuild shutdown failed: {ex.Message}"); }

        try { window.Close(); }
        catch (Exception ex) { Diag.Write($"osd rebuild close failed: {ex.Message}"); }

        Diag.Write("osd window rebuilt");
    }

    /// <summary>
    /// 卡片或它的前置状态（剪贴板合并窗口期）是否在场。空闲收缩（<see cref="MemoryTrim"/>）
    /// 靠它判断「UI 上没有任何东西」。WPF 的 IsVisible 在 Show 后、隐藏动画期间都是 true，
    /// 所以这里不会在卡片淡出 halfway 时误判空闲。
    /// </summary>
    public bool IsBusyShowing => _clipPending.IsEnabled || (_window?.IsVisible ?? false);

    /// <summary>
    /// 锁定键的显示入口。状态由 <see cref="LockState"/> 统一给出，这里不再自己去问系统。
    /// </summary>
    /// <remarks>
    /// 早先这里会再读一次 GetKeyState 并起个 250ms 的定时器"校验"：那是本线程消息队列的
    /// 镜像，前台是提权窗口时根本不更新，校验只会把正确状态又改回错的。现在状态来源只有
    /// 一个，也就没有需要校验的第二个答案了。
    /// </remarks>
    public void OnLockToggled(TipKind kind, bool on)
    {
        if (!IsEnabled(kind)) return;
        Show(kind, on);
    }

    public void OnInsertPressed(TipKind kind)
    {
        if (!IsEnabled(kind)) return;
        Show(kind, null);
    }

    public void OnClipboardPressed(TipKind kind)
    {
        if (!IsEnabled(kind)) return;
        if (kind == TipKind.Paste)
        {
            Show(kind, null);
            return;
        }
        _clipPendingKind = kind;
        _clipPending.Stop();
        _clipPending.Start();
    }

    private void OnClipboardUpdated(uint seq)
    {
        string formats = ClipboardFormats();
        bool hasContent = formats != "none";

        if (_clipPending.IsEnabled)
        {
            _clipPending.Stop();
            if (!hasContent)
            {
                Diag.Write($"clip seq={seq} formats={formats} path=intent dropped(empty)");
                return;
            }
            Diag.Write($"clip seq={seq} formats={formats} path=intent kind={_clipPendingKind}");
            Show(_clipPendingKind, null);
            return;
        }

        if (!AppSettings.Instance.ShowCopy || !AppSettings.Instance.ShowAnyCopy)
        {
            Diag.Write($"clip seq={seq} formats={formats} path=any dropped(disabled)");
            return;
        }
        if (!hasContent)
        {
            Diag.Write($"clip seq={seq} formats={formats} path=any dropped(empty)");
            return;
        }
        if (Environment.TickCount64 - _lastShowTick < ClipMergeMs)
        {
            Diag.Write($"clip seq={seq} formats={formats} path=any dropped(merge)");
            return;
        }
        Diag.Write($"clip seq={seq} formats={formats} path=any");
        Show(TipKind.Copy, null);
    }

    private static string ClipboardFormats()
    {
        string[] names = { "text", "files", "bmp", "dib", "emf", "wmf" };
        uint[] formats =
        {
            NativeMethods.CF_UNICODETEXT, NativeMethods.CF_HDROP, NativeMethods.CF_BITMAP,
            NativeMethods.CF_DIB, NativeMethods.CF_ENHMETAFILE, NativeMethods.CF_METAFILEPICT,
        };
        var found = new List<string>(names.Length);
        for (int i = 0; i < formats.Length; i++)
        {
            if (NativeMethods.IsClipboardFormatAvailable(formats[i])) found.Add(names[i]);
        }
        return found.Count == 0 ? "none" : string.Join(",", found);
    }

    private void Show(TipKind kind, bool? state)
    {
        _lastShowTick = Environment.TickCount64;
        Window.ShowTip(kind, state, AppSettings.Instance.DisplaySeconds);
    }

    public void ShowTest(TipKind kind, bool? state, double? hold = null)
    {
        double seconds = hold ?? AppSettings.Instance.DisplaySeconds;
        if (kind == TipKind.Language) Window.ShowLanguage(InputTipText.For(InputState.Current()), seconds);
        else Window.ShowTip(kind, state, seconds);
    }

    public void ShowWelcome(double? hold = null)
    {
        _lastShowTick = Environment.TickCount64;
        Window.ShowWelcome(Loc.T("WelcomeTitle"), Loc.T("WelcomeSubtitle"), hold ?? WelcomeSeconds);
    }

    private const double WelcomeSeconds = 5;

    public void OnLanguageChanged(IntPtr hkl)
    {
        if (!IsEnabled(TipKind.Language)) return;
        ShowLanguageTip(LanguageNames.Display(hkl));
    }

    public void OnImeModeChanged(bool native)
    {
        if (!IsEnabled(TipKind.Language)) return;
        ShowLanguageTip(Loc.T(native ? "ImeChinese" : "ImeEnglish"));
    }

    /// <summary>
    /// 焦点切换带来的输入状态变化（对应系统的「允许我为每个应用窗口使用不同输入法」）。
    /// 文案与按键路径完全一致：语言变了报语言名，只有中英文模式变了报模式——这样
    /// 两条路径对同一次变化弹出的卡逐字相同，<see cref="ShowLanguageTip"/> 的去重
    /// 才认得出来。
    /// </summary>
    public void OnInputStateRestored(InputState now, InputState before)
    {
        if (!IsEnabled(TipKind.Language)) return;
        if (now.Hkl != before.Hkl)
        {
            ShowLanguageTip(LanguageNames.Display(now.Hkl));
        }
        else
        {
            ShowLanguageTip(Loc.T(now.IsNative ? "ImeChinese" : "ImeEnglish"));
        }
    }

    private string _lastLanguageText = string.Empty;
    private long _lastLanguageTick;

    private void ShowLanguageTip(string text)
    {
        long tick = Environment.TickCount64;
        // 按键监听和焦点监听可能对同一次变化各报一次（观察窗重叠、Win+Space 的
        // 输入指示器浮层也会送来前台事件），同一句话 700ms 内弹两次看起来像故障，
        // 挡掉。两条路径的文案格式刻意保持一致，这里才比得出"同一句话"。
        if (text == _lastLanguageText && tick - _lastLanguageTick < 700) return;
        _lastLanguageText = text;
        _lastLanguageTick = tick;
        _lastShowTick = tick;
        Window.ShowLanguage(text, AppSettings.Instance.DisplaySeconds);
    }

    public void PreviewSize(double seconds = 1.2) => Window.PreviewSize(seconds);

    public void PreviewAppearance(double seconds = 1.2) => Window.PreviewAppearance(seconds);

    public static bool IsEnabled(TipKind k) => k switch
    {
        TipKind.CapsLock => AppSettings.Instance.ShowCapsLock,
        TipKind.NumLock => AppSettings.Instance.ShowNumLock,
        TipKind.ScrollLock => AppSettings.Instance.ShowScrollLock,
        TipKind.Copy => AppSettings.Instance.ShowCopy,
        TipKind.Paste => AppSettings.Instance.ShowPaste,
        TipKind.Cut => AppSettings.Instance.ShowCut,
        TipKind.Language => AppSettings.Instance.ShowLanguageTip,
        _ => AppSettings.Instance.ShowInsert,
    };
}
