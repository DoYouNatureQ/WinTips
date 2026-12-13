using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Navigation;
using WinTips.Core;
using WinTips.Native;

namespace WinTips.UI;

public partial class LicenseWindow : Window
{
    private const string AgreementResourceSuffix = "LICENSE_Fonts.txt";

    private const double PreferredWidth = 580;

    private bool _agreementOpen;

    public LicenseWindow()
    {
        InitializeComponent();
        ApplyPlatformChrome();
        RefreshSubtitle();
        RefreshAgreementToggle();
        RefreshContributors();
        ApplyTheme();
        LoadAgreement();

        Loc.Changed += OnLocChanged;
        ThemeHelper.Changed += ApplyTheme;
        Contributors.Changed += OnContributorsChanged;
        Closed += (_, _) =>
        {
            Loc.Changed -= OnLocChanged;
            ThemeHelper.Changed -= ApplyTheme;
            Contributors.Changed -= OnContributorsChanged;
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close();
            e.Handled = true;
        };
    }

    private void ApplyPlatformChrome()
    {
        if (DwmChrome.SupportsFluent) return;
        WindowStyle = WindowStyle.None;
        LegacyCaption.Visibility = Visibility.Visible;
    }

    private void RefreshSubtitle() =>
        Subtitle.Text = Loc.Format("LicenseSubtitle", AppInfo.DisplayVersion);

    private void OnLocChanged()
    {
        RefreshSubtitle();
        RefreshAgreementToggle();
        RefreshContributors();
    }

    private void OnContributorsChanged() =>
        Dispatcher.BeginInvoke(RefreshContributors);

    private void RefreshContributors()
    {
        var logins = Contributors.Cached;
        if (logins is not { Count: > 0 })
        {
            ContributorsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ContributorsPanel.Visibility = Visibility.Visible;
        ContributorsText.Inlines.Clear();
        ContributorsText.Inlines.Add(new Run(Loc.T("LicenseContributors")));

        for (int i = 0; i < logins.Count; i++)
        {
            if (i > 0) ContributorsText.Inlines.Add(new Run("、"));

            var link = new Hyperlink
            {
                NavigateUri = new Uri("https://github.com/" + Uri.EscapeDataString(logins[i])),
                TextDecorations = null,
            };
            link.Inlines.Add(new Run(logins[i]));
            link.RequestNavigate += OfficialLink_RequestNavigate;
            ContributorsText.Inlines.Add(link);
        }
    }

    private void RefreshAgreementToggle()
    {
        AgreementToggle.Inlines.Clear();
        AgreementToggle.Inlines.Add(new Run(Loc.T(_agreementOpen ? "LicenseHideAgreement" : "LicenseShowAgreement")));
    }

    private void AgreementToggle_Click(object sender, RoutedEventArgs e)
    {
        _agreementOpen = !_agreementOpen;
        TextCard.Visibility = _agreementOpen ? Visibility.Visible : Visibility.Collapsed;
        RefreshAgreementToggle();

        if (!_agreementOpen) return;
        AgreementText.CaretIndex = 0;
        AgreementText.ScrollToHome();
    }

    private void ApplyTheme()
    {
        bool dark = ThemeHelper.IsDarkTheme;
        ThemeHelper.ApplyTemplateResources(this, dark);

        var primary = new SolidColorBrush(ThemeHelper.TextPrimary(dark));
        var secondary = new SolidColorBrush(ThemeHelper.TextSecondary(dark));

        Foreground = primary;

        Subtitle.Foreground = secondary;
        FontDesc.Foreground = secondary;
        Credit.Foreground = secondary;
        ContributorsText.Foreground = secondary;
        Sep1.Background = new SolidColorBrush(ThemeHelper.Divider(dark));
        Sep2.Background = new SolidColorBrush(ThemeHelper.Divider(dark));

        AgreementText.Foreground = primary;
        AgreementText.CaretBrush = primary;
        AgreementText.SelectionBrush = new SolidColorBrush(ThemeHelper.Tint(ThemeHelper.AccentColor, 0x66));

        ApplyChrome();
    }

    private void ApplyChrome()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        bool dark = ThemeHelper.IsDarkTheme;
        var surface = new SolidColorBrush(ThemeHelper.WindowSurface(dark));
        var src = HwndSource.FromHwnd(hwnd);

        DwmChrome.TrySetDarkTitleBar(hwnd, dark);
        DwmChrome.TrySetCorner(hwnd, NativeMethods.DWMWCP_ROUND);
        DwmChrome.TrySetBackdrop(hwnd, NativeMethods.DWMSBT_NONE);
        DwmChrome.SetFrameExtended(hwnd, false);
        if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = surface.Color;
        Background = surface;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyChrome();
        FitToScreen();
    }

    private void FitToScreen() => WindowFit.ClampToScreen(this, PreferredWidth);

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        FitToScreen();
    }

    private void LoadAgreement()
    {
        try
        {
            var asm = typeof(LicenseWindow).Assembly;
            string? name = Array.Find(asm.GetManifestResourceNames(),
                n => n.EndsWith(AgreementResourceSuffix, StringComparison.OrdinalIgnoreCase));

            if (name is null)
            {
                AgreementText.Text = "License text is missing from this build.";
                return;
            }

            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null)
            {
                AgreementText.Text = "License text is missing from this build.";
                return;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            AgreementText.Text = Reflow(reader.ReadToEnd());
            AgreementText.CaretIndex = 0;
            AgreementText.ScrollToHome();
        }
        catch (Exception)
        {
            AgreementText.Text = "License text could not be loaded.";
        }
    }

    private static string Reflow(string raw)
    {
        var output = new StringBuilder();
        var paragraph = new StringBuilder();

        void FlushParagraph()
        {
            if (paragraph.Length == 0) return;
            output.AppendLine(paragraph.ToString());
            paragraph.Clear();
        }

        foreach (string line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            string text = line.Trim();

            if (text.Length == 0)
            {
                FlushParagraph();
                if (output.Length > 0) output.AppendLine();
                continue;
            }

            if (text.Trim('-').Length == 0)
            {
                FlushParagraph();
                output.AppendLine(text);
                output.AppendLine();
                continue;
            }

            bool startsSection = text[0] == '"' ||
                                 (char.IsDigit(text[0]) && text.Length > 1 && (text[1] == '.' || text[1] == ')'));
            if (startsSection) FlushParagraph();

            if (paragraph.Length > 0) paragraph.Append(' ');
            paragraph.Append(text);
        }

        FlushParagraph();
        return output.ToString().TrimEnd();
    }

    private void LegacyCaption_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) {  }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OfficialLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = e.Uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception)
        {
        }

        e.Handled = true;
    }
}
