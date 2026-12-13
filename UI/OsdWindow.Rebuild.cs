using System.Windows;
using System.Windows.Media;

namespace WinTips.UI;

public partial class OsdWindow
{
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

        Root.BeginAnimation(UIElement.OpacityProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _visible = false;
        _hiding = false;

        try { Hide(); }
        catch (InvalidOperationException) { }
    }
}
