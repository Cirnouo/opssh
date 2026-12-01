using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Opssh.Tray;

public sealed partial class ElevationShieldIcon : UserControl
{
    public ElevationShieldIcon()
    {
        Width = Height = 16;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        if (ApplicationIcon.ReadElevationShield() is { } pixels)
        {
            var bitmap = new WriteableBitmap(ApplicationIcon.Size, ApplicationIcon.Size);
            using (var stream = bitmap.PixelBuffer.AsStream())
                stream.Write(pixels);
            bitmap.Invalidate();
            Content = new Image { Source = bitmap };
        }
        else
            Content = new FontIcon { Glyph = "\uE72E", FontSize = 16 };
    }
}
