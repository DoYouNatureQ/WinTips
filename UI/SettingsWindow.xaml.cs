using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Navigation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinTips.Core;
using WinTips.Native;

namespace WinTips.UI;

public partial class SettingsWindow : Window
{
    private readonly Action<TipKind, bool?>? _showTest;

    private readonly Action<double>? _previewSize;

    private readonly Action<double>? _previewAppearance;

    private bool _draggingScale;

    private bool _draggingGlass;

    private const double DragPreviewSeconds = 8;

    private const double PreferredWidth = 800;

    // 低于该宽度时双列卡片装不下，切单列纵向堆叠（小屏 / 高缩放场景）。
    private const double CompactWidthThreshold = 740;

    private bool _compactLayout;

    private bool _glassApplied;

    public SettingsWindow(Action<TipKind, bool?>? showTest = null, Action<double>? previewSize = null,
                          Action<double>? previewAppearance = null)
    {
        _showTest = showTest;
        _previewSize = previewSize;
        _previewAppearance = previewAppearance;
        InitializeComponent();
        ApplyPlatformChrome();
        ApplyVersionText();
        ApplyTheme();
        LoadValues();
        WireEvents();
        TrySetIcon();

        // 系统「透明效果」可能在本页开着的时候被改掉，每次回到本窗口重算一次可用性。
        Activated += (_, _) => RefreshGlassUi();

        Loc.Changed += RefreshValueLabels;
        ThemeHelper.Changed += OnSystemThemeChanged;
        UpdateChecker.Changed += OnUpdateCheckChanged;
        Closed += (_, _) =>
        {
            Loc.Changed -= RefreshValueLabels;
            ThemeHelper.Changed -= OnSystemThemeChanged;
            UpdateChecker.Changed -= OnUpdateCheckChanged;
        };

        // Store 打包版的更新走商店，GitHub 检查相关的设置项与页脚链接一并移除。
        if (StartupManager.IsPackaged)
        {
            SepB7.Visibility = Visibility.Collapsed;
            UpdateRowPanel.Visibility = Visibility.Collapsed;
            FooterText.Inlines.Remove(FooterSepRun);
            FooterText.Inlines.Remove(ReleasesLink);
        }

        // 打开设置页时强制检查一次（绕过 24h 节流；CheckForUpdates 关闭时不查）。
        // 已有检查在跑或刚查完也安全：_busy 防并发，结果落盘即刷新红点。
        ApplyUpdateState();
        UpdateChecker.StartBackgroundCheck(0, bypassThrottle: true);
    }

    private void OnSystemThemeChanged()
    {
        ApplyTheme();
        ApplyChrome();
        RefreshGlassUi();
    }

    private void ApplyPlatformChrome()
    {
        if (DwmChrome.SupportsFluent) return;
        WindowStyle = WindowStyle.None;
        LegacyCaption.Visibility = Visibility.Visible;
    }

    private void LegacyCaption_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) {  }
    }

    private void LegacyClose_Click(object sender, RoutedEventArgs e) => Close();

    private void ApplyVersionText() => VersionRun.Text = $"WinTips {AppInfo.DisplayVersion}";

    private void OnUpdateCheckChanged() => Dispatcher.InvokeAsync(ApplyUpdateState);

    private void ApplyUpdateState()
    {
        bool hasUpdate = UpdateChecker.HasUpdate;
        UpdateDot.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;

        // 只有成功联网查过至少一次才敢说"已是最新版本"；结果出来前保持
        // "获取最新版本"，避免打开设置页瞬间（检查尚未返回）闪一下假状态。
        bool checkedOnce = AppSettings.Instance.LastUpdateCheckAt is not null;
        ReleasesLinkRun.Text = Loc.T(hasUpdate || !checkedOnce ? "GetLatestVersion" : "AlreadyLatest");
    }

    private void RefreshValueLabels()
    {
        UpdateDurationText(DurationSlider.Value);
        UpdateAnimSpeedText(AnimSpeedSlider.Value);
        UpdateTipScaleText(TipScaleSlider.Value);
        if (StartupHint.Visibility == Visibility.Visible) ShowStartupHint(_lastStartupResult);
        RebuildFontChoices();
        ApplyUpdateState();
        // 提示文案是代码赋值的，不是 loc:Tr 绑定，切换语言后要跟着重算一次。
        RefreshGlassUi();
    }

    private void ApplyTheme()
    {
        bool dark = ThemeHelper.IsDarkTheme;
        ThemeHelper.ApplyTemplateResources(this, dark);

        Foreground = new SolidColorBrush(ThemeHelper.TextPrimary(dark));
        var secondary = new SolidColorBrush(ThemeHelper.TextSecondary(dark));
        SubText.Foreground = secondary;
        DurationText.Foreground = secondary;
        AnimSpeedText.Foreground = secondary;
        TipScaleText.Foreground = secondary;
        GlassOpacityLabel.Foreground = secondary;
        GlassOpacityText.Foreground = secondary;
        GlassHint.Foreground = secondary;
        AnyCopyDesc.Foreground = secondary;
        LanguageDesc.Foreground = secondary;
        LangWindowSwitchDesc.Foreground = secondary;
        StartupHint.Foreground = secondary;
        ExportLogHint.Foreground = secondary;
        FooterText.Foreground = secondary;
        VersionLink.Foreground = secondary;
        LblKeys.Foreground = secondary;
        LblBehavior.Foreground = secondary;

        var divider = new SolidColorBrush(ThemeHelper.Divider(dark));
        foreach (var sep in new[] { SepK1, SepK2, SepK3, SepK4, SepK5, SepK6, SepK7, SepK8, SepK8b, SepK8c, SepK9, SepB1, SepB2, SepB2b, SepB3, SepB4, SepB5, SepB6, SepB7, SepB8 })
            sep.Background = divider;
    }

    private void LoadValues()
    {
        var s = AppSettings.Instance;
        CapsToggle.IsChecked = s.ShowCapsLock;
        NumToggle.IsChecked = s.ShowNumLock;
        ScrollToggle.IsChecked = s.ShowScrollLock;
        InsertToggle.IsChecked = s.ShowInsert;
        CopyToggle.IsChecked = s.ShowCopy;
        PasteToggle.IsChecked = s.ShowPaste;
        CutToggle.IsChecked = s.ShowCut;
        AnyCopyToggle.IsChecked = s.ShowAnyCopy;
        LanguageToggle.IsChecked = s.ShowLanguageTip;
        LangWindowSwitchToggle.IsChecked = s.ShowLanguageOnWindowSwitch;
        DurationSlider.Value = Math.Clamp(s.DisplaySeconds, 0.5, 5);
        UpdateDurationText(DurationSlider.Value);
        AnimSpeedSlider.Value = Math.Clamp(s.AnimationSpeed, 0, 3);
        UpdateAnimSpeedText(s.AnimationSpeed);
        TipScaleSlider.Value = Math.Round(AppSettings.NormalizeScale(s.TipScale), 1);
        UpdateTipScaleText(TipScaleSlider.Value);
        GlassToggle.IsChecked = s.TipGlass;
        GlassOpacitySlider.Value = Math.Round(AppSettings.NormalizeGlassOpacity(s.TipGlassOpacity) / 0.05) * 0.05;
        UpdateGlassOpacityText(GlassOpacitySlider.Value);
        RefreshGlassUi();
        LoadPlacement();
        FocusMonitorToggle.IsChecked = s.TipFollowFocus;
        StartupToggle.IsChecked = StartupManager.IsEnabled();
        UpdateToggle.IsChecked = AppSettings.Instance.CheckForUpdates;
        LangCombo.ItemsSource = Loc.Options;
        SyncLanguageUi();
        RefreshPlacementUi();
        RebuildFontChoices();
    }

    private void RefreshPlacementUi()
    {
        bool custom = AppSettings.Instance.HasCustomPosition;
        ResetPosBtn.IsEnabled = custom;
        bool presetEnabled = !custom;
        PosTop.IsEnabled = presetEnabled;
        PosBottom.IsEnabled = presetEnabled;
        PosLeft.IsEnabled = presetEnabled;
        PosCenter.IsEnabled = presetEnabled;
        PosRight.IsEnabled = presetEnabled;
    }

    private void OpenPlacementPicker()
    {
        var picker = new PlacementPickerWindow { Owner = this };
        picker.Saved += (left, top) =>
        {
            Save(v => { v.CustomLeft = left; v.CustomTop = top; });
            RefreshPlacementUi();
            _showTest?.Invoke(TipKind.CapsLock, true);
        };
        picker.ShowDialog();
        RefreshPlacementUi();
    }

    private bool _syncingPlacement;
    private bool _syncingGlass;

    private void LoadPlacement()
    {
        var s = AppSettings.Instance;
        string h = AppSettings.NormalizePlacement(s.TipPlacement);
        string v = AppSettings.NormalizeVertical(s.TipVertical);

        _syncingPlacement = true;
        try
        {
            PosTop.IsChecked = v == AppSettings.PlacementTop;
            PosBottom.IsChecked = v == AppSettings.PlacementBottom;
            PosLeft.IsChecked = h == AppSettings.PlacementLeft;
            PosCenter.IsChecked = h == AppSettings.PlacementCenter;
            PosRight.IsChecked = h == AppSettings.PlacementRight;
        }
        finally { _syncingPlacement = false; }
    }

    private void OnPresetChecked(string? horizontal, string? vertical)
    {
        if (_syncingPlacement) return;
        Save(v =>
        {
            if (horizontal != null) v.TipPlacement = horizontal;
            if (vertical != null) v.TipVertical = vertical;
        });
        _showTest?.Invoke(TipKind.CapsLock, true);
    }

    private void ApplyFollowFocus(bool enable)
    {
        Save(v => v.TipFollowFocus = enable);
        _showTest?.Invoke(TipKind.CapsLock, true);
    }

    private static string AnimSpeedLabel(double speed)
    {
        if (speed <= 0) return Loc.T("AnimNone");
        string x = speed == Math.Floor(speed) ? $"{speed:0}x" : $"{speed:0.#}x";
        return Loc.Format("ValueAnimSpeed", x, AppSettings.AnimationMs(speed));
    }

    private void UpdateAnimSpeedText(double speed) => AnimSpeedText.Text = AnimSpeedLabel(speed);

    private void UpdateTipScaleText(double scale)
    {
        TipScaleText.Text = $"{(int)Math.Round(scale * 100)}%";
        ResetScaleBtn.IsEnabled = Math.Abs(scale - 1) > 0.001;
    }

    private void UpdateGlassOpacityText(double opacity) =>
        GlassOpacityText.Text = $"{(int)Math.Round(AppSettings.NormalizeGlassOpacity(opacity) * 100)}%";

    private void RefreshGlassUi()
    {
        // 能不能真的做成玻璃，不只是开关说了算：系统「透明效果」关掉、高对比度、
        // 省电模式，或者这台机器根本没有可用的模糊实现时，卡片都会退回不透明样式。
        // 那种情况下开关和滑块调的都是一层不存在的纱，索性显示为关并锁住，不让用户
        // 拨到空转状态；用户原来的偏好仍留在设置里，条件恢复后照原样显示。
        bool platformReady = ThemeHelper.GlassPlatformReady;
        // 复用上面的 platformReady，不再走一遍 GlassAvailable —— 那会把
        // DwmIsCompositionEnabled 与注册表读各多算一次。
        bool glassable = platformReady && ThemeHelper.GlassAllowed;
        bool wanted = AppSettings.Instance.TipGlass;

        _syncingGlass = true;
        try { GlassToggle.IsChecked = glassable && wanted; }
        finally { _syncingGlass = false; }
        GlassToggle.IsEnabled = glassable;

        bool usable = glassable && wanted;
        GlassOpacitySlider.IsEnabled = usable;
        GlassOpacityLabel.Opacity = usable ? 1 : 0.45;
        GlassOpacityText.Opacity = usable ? 1 : 0.45;

        if (usable)
        {
            GlassHint.Visibility = Visibility.Collapsed;
            return;
        }

        // 几种成因的解法不同，指错了用户会去改一个没用的开关。
        GlassHint.Text = Loc.T(!platformReady ? "GlassHintNoBackdrop"
            : ThemeHelper.HighContrast ? "GlassHintHighContrast"
            : ThemeHelper.BatterySaver ? "GlassHintBatterySaver"
            : glassable ? "GlassHintToggleOff" : "GlassHintSystemOff");
        GlassHint.Visibility = Visibility.Visible;
    }

    private void ApplyGlass(bool enable)
    {
        Save(v => v.TipGlass = enable);
        RefreshGlassUi();
        _previewAppearance?.Invoke(AppSettings.Instance.DisplaySeconds);
    }

    private void GlassOpacitySlider_DragStarted(object sender, DragStartedEventArgs e) => _draggingGlass = true;

    private void GlassOpacitySlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _draggingGlass = false;
        _previewAppearance?.Invoke(AppSettings.Instance.DisplaySeconds);
    }

    private void ApplyGlassOpacity(double value)
    {
        double opacity = AppSettings.NormalizeGlassOpacity(value);
        UpdateGlassOpacityText(opacity);
        SaveSoon(v => v.TipGlassOpacity = opacity);
        _previewAppearance?.Invoke(_draggingGlass ? DragPreviewSeconds : AppSettings.Instance.DisplaySeconds);
    }

    private void TipScaleSlider_DragStarted(object sender, DragStartedEventArgs e) => _draggingScale = true;
    private void TipScaleSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _draggingScale = false;
        _previewSize?.Invoke(AppSettings.Instance.DisplaySeconds);
    }

    private void ApplyTipScale(double value)
    {
        double scale = AppSettings.NormalizeScale(value);
        UpdateTipScaleText(scale);
        SaveSoon(v => v.TipScale = scale);
        _previewSize?.Invoke(_draggingScale ? DragPreviewSeconds : AppSettings.Instance.DisplaySeconds);
    }

    private void WireEvents()
    {
        SizeChanged += (_, _) => UpdateCompactLayout();

        CapsToggle.Checked += (_, _) => Save(v => v.ShowCapsLock = true);
        CapsToggle.Unchecked += (_, _) => Save(v => v.ShowCapsLock = false);
        NumToggle.Checked += (_, _) => Save(v => v.ShowNumLock = true);
        NumToggle.Unchecked += (_, _) => Save(v => v.ShowNumLock = false);
        ScrollToggle.Checked += (_, _) => Save(v => v.ShowScrollLock = true);
        ScrollToggle.Unchecked += (_, _) => Save(v => v.ShowScrollLock = false);
        InsertToggle.Checked += (_, _) => Save(v => v.ShowInsert = true);
        InsertToggle.Unchecked += (_, _) => Save(v => v.ShowInsert = false);
        CopyToggle.Checked += (_, _) => Save(v => v.ShowCopy = true);
        CopyToggle.Unchecked += (_, _) => Save(v => v.ShowCopy = false);
        PasteToggle.Checked += (_, _) => Save(v => v.ShowPaste = true);
        PasteToggle.Unchecked += (_, _) => Save(v => v.ShowPaste = false);
        CutToggle.Checked += (_, _) => Save(v => v.ShowCut = true);
        CutToggle.Unchecked += (_, _) => Save(v => v.ShowCut = false);
        AnyCopyToggle.Checked += (_, _) => Save(v => v.ShowAnyCopy = true);
        AnyCopyToggle.Unchecked += (_, _) => Save(v => v.ShowAnyCopy = false);
        LanguageToggle.Checked += (_, _) => Save(v => v.ShowLanguageTip = true);
        LanguageToggle.Unchecked += (_, _) => Save(v => v.ShowLanguageTip = false);
        LangWindowSwitchToggle.Checked += (_, _) => Save(v => v.ShowLanguageOnWindowSwitch = true);
        LangWindowSwitchToggle.Unchecked += (_, _) => Save(v => v.ShowLanguageOnWindowSwitch = false);

        DurationSlider.ValueChanged += (_, e) =>
        {
            UpdateDurationText(e.NewValue);
            SaveSoon(v => v.DisplaySeconds = e.NewValue);
        };

        AnimSpeedSlider.ValueChanged += (_, e) =>
        {
            double speed = Math.Round(e.NewValue, 1);
            UpdateAnimSpeedText(speed);
            SaveSoon(v => v.AnimationSpeed = speed);
        };

        TipScaleSlider.ValueChanged += (_, e) => ApplyTipScale(e.NewValue);

        GlassToggle.Checked += (_, _) => { if (_syncingGlass) return; ApplyGlass(true); };
        GlassToggle.Unchecked += (_, _) => { if (_syncingGlass) return; ApplyGlass(false); };
        GlassOpacitySlider.ValueChanged += (_, e) => ApplyGlassOpacity(e.NewValue);

        ResetScaleBtn.Click += (_, _) =>
        {
            TipScaleSlider.Value = 1.0;
            if (Math.Abs(AppSettings.NormalizeScale(AppSettings.Instance.TipScale) - 1) > 0.001) ApplyTipScale(1.0);
        };

        StartupToggle.Checked += (_, _) => ApplyStartup(true);
        StartupToggle.Unchecked += (_, _) => ApplyStartup(false);

        UpdateToggle.Checked += (_, _) => Save(v => v.CheckForUpdates = true);
        UpdateToggle.Unchecked += (_, _) => Save(v => v.CheckForUpdates = false);

        ExportLogBtn.Click += ExportLog_Click;
        _exportHintReset.Tick += (_, _) =>
        {
            _exportHintReset.Stop();
            ExportLogHint.Visibility = Visibility.Collapsed;
        };

        LangSystemToggle.Checked += (_, _) =>
        {
            if (_syncingLanguage) return;
            SetLanguage(AppLanguage.System);
        };
        LangSystemToggle.Unchecked += (_, _) =>
        {
            if (_syncingLanguage) return;
            if (LangCombo.SelectedItem is LanguageOption option) SetLanguage(option.Language);
        };
        // 打开下拉只是浏览，不改变语言设置；只有真正点选某一项才提交（见 HookLanguageItemClicks）。
        LangCombo.DropDownOpened += (_, _) => HookLanguageItemClicks();
        LangCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingLanguage) return;
            if (LangCombo.SelectedItem is LanguageOption option) SetLanguage(option.Language);
        };

        FontCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingFont) return;
            if (FontCombo.SelectedItem is FontChoice choice) ApplyUiFont(choice);
        };

        PosTop.Checked += (_, _) => OnPresetChecked(null, AppSettings.PlacementTop);
        PosBottom.Checked += (_, _) => OnPresetChecked(null, AppSettings.PlacementBottom);
        PosLeft.Checked += (_, _) => OnPresetChecked(AppSettings.PlacementLeft, null);
        PosCenter.Checked += (_, _) => OnPresetChecked(AppSettings.PlacementCenter, null);
        PosRight.Checked += (_, _) => OnPresetChecked(AppSettings.PlacementRight, null);

        FocusMonitorToggle.Checked += (_, _) => ApplyFollowFocus(true);
        FocusMonitorToggle.Unchecked += (_, _) => ApplyFollowFocus(false);

        CustomPosBtn.Click += (_, _) => OpenPlacementPicker();
        ResetPosBtn.Click += (_, _) =>
        {
            Save(v => { v.CustomLeft = null; v.CustomTop = null; });
            LoadPlacement();
            RefreshPlacementUi();
            _showTest?.Invoke(TipKind.CapsLock, true);
        };
    }

    private bool _syncingStartup;

    private StartupChangeResult _lastStartupResult = StartupChangeResult.Ok;

    private readonly DispatcherTimer _exportHintReset = new() { Interval = TimeSpan.FromSeconds(6) };

    /// <summary>不过滤时兜底读多少行：全量日志按行数截，防止极端情况下正文失控。</summary>
    private const int ExportLogTailLines = 150;

    /// <summary>滤掉前台流水账后保留的行数。</summary>
    private const int ExportLogFilteredLines = 150;

    /// <summary>
    /// issue 新建页 body 参数的长度上限。GitHub 对 URL 里的 body 没有公开的硬限制，
    /// 但过长会被部分浏览器或代理截断；超过上限时 URL 里只带截断版，完整正文在剪贴板
    /// 里兜底，提示语会引导用户粘贴。
    /// </summary>
    private const int ExportLogMaxBodyChars = 4000;

    /// <summary>
    /// 一键反馈：读日志尾部 → 预填进 GitHub 新建 issue 页 → 剪贴板同步放一份兜底。
    /// 前台切换流水账（fg 行）在日志里占九成，对排查毫无信息量，滤掉之后尾部通常只剩
    /// 几 KB，装得进 URL——用户点开链接就看到日志，不用再手动粘贴。
    /// </summary>
    private void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        Diag.Write("diagnostics exported from settings");

        string tail = Diag.ReadTail(ExportLogFilteredLines, IsForegroundNoise);
        if (tail.Length == 0) tail = Diag.ReadTail(ExportLogTailLines);

        if (tail.Length == 0)
        {
            ShowExportHint("ExportLogMissing");
            return;
        }

        var settings = AppSettings.Instance;
        string header = $"WinTips {AppInfo.Version} · {Environment.OSVersion.VersionString}"
            + $" · langTip={(settings.ShowLanguageTip ? "on" : "off")}"
            + $" windowSwitchTip={(settings.ShowLanguageOnWindowSwitch ? "on" : "off")}"
            + $" ime={ImeNames.Describe(InputState.Current().Hkl)}";
        string body = header + "\n\n```\n" + tail + "\n```";

        bool copied = false;
        try
        {
            Clipboard.SetText(body);
            copied = true;
        }
        catch
        {
            // 剪贴板被其他进程占着是常态小概率事件；URL 预填不受影响，提示语兜底。
        }

        string urlBody = body.Length <= ExportLogMaxBodyChars ? body : body[..ExportLogMaxBodyChars];

        // 标题也预填：用户剩的唯一动作就是点 Submit。标题是通用文案，具体问题
        // （哪个输入法、什么现象）由提交者在标题或正文里补一句。
        string title = Loc.Format("ExportLogTitle", AppInfo.Version);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/DoYouNatureQ/WinTips/issues/new?title="
                           + Uri.EscapeDataString(title)
                           + "&body=" + Uri.EscapeDataString(urlBody),
                UseShellExecute = true,
            });
        }
        catch
        {
            // 打不开浏览器（无默认浏览器、策略限制）时剪贴板里还有完整日志，提示已给出。
        }

        ShowExportHint(copied ? "ExportLogCopied" : "ExportLogFailed");
    }

    /// <summary>日志行格式为 "HH:mm:ss.fff 消息"，前台切换流水账在第 13 列起以 "fg " 开头。</summary>
    private static bool IsForegroundNoise(string line) =>
        line.Length > 16 && line[12] == ' ' && line.AsSpan(13).StartsWith("fg ");

    private void ShowExportHint(string key)
    {
        ExportLogHint.Text = Loc.T(key);
        ExportLogHint.Visibility = Visibility.Visible;
        _exportHintReset.Stop();
        _exportHintReset.Start();
    }

    private void ApplyStartup(bool enable)
    {
        if (_syncingStartup) return;

        var result = StartupManager.SetEnabled(enable);
        bool actual = StartupManager.IsEnabled();

        _syncingStartup = true;
        try { StartupToggle.IsChecked = actual; }
        finally { _syncingStartup = false; }

        Save(v => v.LaunchAtStartup = actual);
        ShowStartupHint(result);
    }

    private void ShowStartupHint(StartupChangeResult result)
    {
        _lastStartupResult = result;

        string? key = result switch
        {
            StartupChangeResult.BlockedByUser => "StartupHintBlockedByUser",
            StartupChangeResult.BlockedByPolicy => "StartupHintBlockedByPolicy",
            StartupChangeResult.Failed => "StartupHintFailed",
            _ => null,
        };

        if (key is null)
        {
            StartupHint.Visibility = Visibility.Collapsed;
            return;
        }

        StartupHint.Text = Loc.T(key);
        StartupHint.Visibility = Visibility.Visible;
    }

    private bool _syncingLanguage;

    private void SyncLanguageUi()
    {
        _syncingLanguage = true;
        try
        {
            LangSystemToggle.IsChecked = Loc.Language == AppLanguage.System;
            LangCombo.SelectedItem = Loc.Options.FirstOrDefault(o => o.Language == Loc.Effective)
                                     ?? Loc.Options.FirstOrDefault();
        }
        finally { _syncingLanguage = false; }
    }

    /// <summary>
    /// 下拉项容器在打开后才生成，这里挂一次点击处理，兜住「点了当前已选中的那一项」
    /// 这种 SelectionChanged 不会触发的情况——此时也应退出「跟随系统」。
    /// </summary>
    private void HookLanguageItemClicks()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!LangCombo.IsDropDownOpen) return;

            foreach (LanguageOption option in LangCombo.Items)
            {
                if (LangCombo.ItemContainerGenerator.ContainerFromItem(option) is not ComboBoxItem container) continue;
                container.PreviewMouseLeftButtonUp -= OnLanguageItemClick;
                container.PreviewMouseLeftButtonUp += OnLanguageItemClick;
            }
        }));
    }

    private void OnLanguageItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBoxItem { DataContext: LanguageOption option }) return;
        if (LangCombo.SelectedItem is not LanguageOption current) return;
        if (!ReferenceEquals(current, option)) return;

        // 等下拉收起后再提交，避免在弹出层内部改动界面语言
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => SetLanguage(option.Language)));
    }

    private void SetLanguage(AppLanguage language)
    {
        Save(v => v.Language = Loc.ToSetting(language));
        Loc.Apply(language);
        SyncLanguageUi();
    }

    private bool _syncingFont;

    private void RebuildFontChoices()
    {
        var choices = FontCatalog.BuildChoices();
        string current = AppFont.CurrentSetting;

        _syncingFont = true;
        try
        {
            FontCombo.ItemsSource = choices;
            FontCombo.SelectedItem =
                choices.FirstOrDefault(c => c.IsDefault
                    ? current.Length == 0
                    : string.Equals(c.Name, current, StringComparison.OrdinalIgnoreCase))
                ?? choices[0];
        }
        finally { _syncingFont = false; }
    }

    private void ApplyUiFont(FontChoice choice)
    {
        string setting = choice.IsDefault ? "" : choice.Name;
        AppFont.Apply(setting);
        Save(v => v.UiFont = setting);
        _showTest?.Invoke(TipKind.CapsLock, true);
    }

    private void Save(Action<AppSettings> apply)
    {
        apply(AppSettings.Instance);
        AppSettings.Instance.Save();
    }

    private void SaveSoon(Action<AppSettings> apply)
    {
        apply(AppSettings.Instance);
        AppSettings.Instance.SaveSoon();
    }

    private void UpdateDurationText(double v) =>
        DurationText.Text = Loc.Format("ValueSeconds", v == Math.Floor(v) ? $"{v:0}" : $"{v:0.#}");

    private void TrySetIcon() => Icon = AppIcons.Source;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyChrome();
        FitToScreen();
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(ChromeWndProc);
    }

    private void FitToScreen() => WindowFit.ClampToScreen(this, PreferredWidth);

    private void UpdateCompactLayout()
    {
        bool compact = ActualWidth > 0 && ActualWidth < CompactWidthThreshold;
        if (compact == _compactLayout) return;
        _compactLayout = compact;

        if (compact)
        {
            ColCard1.Width = new GridLength(1, GridUnitType.Star);
            ColGap.Width = new GridLength(0);
            ColCard2.Width = new GridLength(0);
            Grid.SetColumn(LblBehavior, 0);
            Grid.SetRow(LblBehavior, 2);
            Grid.SetColumn(Card2, 0);
            Grid.SetRow(Card2, 3);
            Panel.Margin = new Thickness(16, 16, 16, 18);
        }
        else
        {
            ColCard1.Width = new GridLength(348);
            ColGap.Width = new GridLength(18);
            ColCard2.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(LblBehavior, 2);
            Grid.SetRow(LblBehavior, 0);
            Grid.SetColumn(Card2, 2);
            Grid.SetRow(Card2, 1);
            Panel.Margin = new Thickness(26, 20, 26, 22);
        }

        // 单列会让内容变高、实际尺寸变化，位置钳制重新排一次。
        WindowFit.SchedulePositionClamp(this);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        FitToScreen();
    }

    private IntPtr ChromeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_SETTINGCHANGE)
        {
            // 系统「透明效果」、高对比度、省电模式都可能在这里变，玻璃可用性要跟着重算，
            // 不然设置页停在前台时改了系统设置，控件状态还是旧的。
            RefreshGlassUi();
            if (ThemeHelper.MicaAllowed != _glassApplied)
            {
                ApplyTheme();
                ApplyChrome();
            }
        }
        return IntPtr.Zero;
    }

    private void ApplyChrome()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var src = HwndSource.FromHwnd(hwnd);
        if (src?.CompositionTarget == null) return;

        bool dark = ThemeHelper.IsDarkTheme;
        var surface = new SolidColorBrush(ThemeHelper.WindowSurface(dark));

        DwmChrome.TrySetDarkTitleBar(hwnd, dark);

        bool mica = ThemeHelper.MicaAllowed && DwmChrome.TrySetBackdrop(hwnd, NativeMethods.DWMSBT_MAINWINDOW);
        _glassApplied = mica;
        if (mica)
        {
            src.CompositionTarget.BackgroundColor = Colors.Transparent;
            DwmChrome.SetFrameExtended(hwnd, true);
            Background = Brushes.Transparent;
            Panel.Background = Brushes.Transparent;
            return;
        }

        DwmChrome.TrySetBackdrop(hwnd, NativeMethods.DWMSBT_NONE);
        DwmChrome.SetFrameExtended(hwnd, false);
        src.CompositionTarget.BackgroundColor = surface.Color;
        Background = surface;
        Panel.Background = surface;
    }

    private void VersionLink_Click(object sender, RoutedEventArgs e) =>
        new LicenseWindow { Owner = this }.ShowDialog();

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = e.Uri.AbsoluteUri,
            UseShellExecute = true
        });

        e.Handled = true;
    }
}
