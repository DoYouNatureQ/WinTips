using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinTips.Native;

namespace WinTips.UI;

internal static class AppIcons
{
    private static BitmapSource? _source;
    private static bool _sourceTried;

    public static BitmapSource? Source
    {
        get
        {
            if (_sourceTried) return _source;
            _sourceTried = true;
            var (handle, owned) = Load(NativeMethods.SM_CXICON);
            try { _source = ToBitmapSource(handle); }
            finally { if (owned && handle != IntPtr.Zero) NativeMethods.DestroyIcon(handle); }
            return _source;
        }
    }

    public static (IntPtr Handle, bool Owned) TrayIcon() => Load(NativeMethods.SM_CXSMICON);

    public static (IntPtr Handle, bool Owned) TrayUpdateIcon()
    {
        const int size = 32;
        const double radius = 7.5;
        const double ring = 9;
        var center = new Point(size - ring - 1, size - ring - 1);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (Source is { } source) dc.DrawImage(source, new Rect(0, 0, size, size));
            dc.DrawEllipse(Brushes.White, null, center, ring, ring);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23)), null, center, radius, radius);
        }

        var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        return ToIcon(target);
    }

    private static (IntPtr Handle, bool Owned) ToIcon(BitmapSource source)
    {
        try
        {
            using var stream = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            encoder.Save(stream);

            byte[] bytes = stream.ToArray();
            var icon = NativeMethods.CreateIconFromResourceEx(bytes, (uint)bytes.Length,
                true, 0x00030000, source.PixelWidth, source.PixelHeight, 0);
            if (icon != IntPtr.Zero) return (icon, true);
        }
        catch { }

        return TrayIcon();
    }

    public static BitmapSource? ToBitmapSource(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
    }

    private static (IntPtr Handle, bool Owned) Load(int metric)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                if (NativeMethods.ExtractIconExW(exe, 0, out var large, out var small, 1) > 0)
                {
                    bool wantSmall = metric == NativeMethods.SM_CXSMICON;
                    var keep = wantSmall ? small : large;
                    var drop = wantSmall ? large : small;
                    if (drop != IntPtr.Zero) NativeMethods.DestroyIcon(drop);
                    if (keep != IntPtr.Zero) return (keep, true);
                }
            }
        }
        catch { }

        return (NativeMethods.LoadIconW(IntPtr.Zero, NativeMethods.IDI_APPLICATION), false);
    }
}
