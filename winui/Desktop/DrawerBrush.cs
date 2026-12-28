using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace Client;

// The legacy drawer used an sRGB tint over a saturated, blurred backdrop.
// Acrylic adds its own luminosity adjustment and noise over the dimmed page.
internal sealed partial class DrawerBrush : XamlCompositionBrushBase
{
    internal bool FilterActive => CompositionBrush != null;

    protected override void OnConnected()
    {
        Ui.Window.AppearanceChanged += Update;
        Update();
    }

    protected override void OnDisconnected()
    {
        Ui.Window.AppearanceChanged -= Update;
        ClearFilter();
    }

    private void ClearFilter()
    {
        var old = CompositionBrush;
        CompositionBrush = null;
        old?.Dispose();
    }

    private void Update()
    {
        var window = Ui.Window;
        var color = window.PopoverColor;
        if (color == FallbackColor && FilterActive == window.BlurBehindDrawers) return;
        FallbackColor = color;
        ClearFilter();
        if (!window.BlurBehindDrawers) return;

        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(window.Content).Compositor;
            using var saturation = new SaturationEffect
            {
                Saturation = 1.6f, Source = new CompositionEffectSourceParameter("Page")
            };
            using var blur = new GaussianBlurEffect
            {
                BlurAmount = 24, BorderMode = EffectBorderMode.Hard, Source = saturation
            };
            color.A = 204;
            using var tint = new ColorSourceEffect { Color = color };
            using var composite = new CompositeEffect { Sources = { blur, tint } };
            using var factory = compositor.CreateEffectFactory(composite);
            var brush = factory.CreateBrush();
            brush.SetSourceParameter("Page", compositor.CreateBackdropBrush());
            CompositionBrush = brush;
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            // A renderer without effects still gets the opaque theme color.
            System.Diagnostics.Debug.WriteLine($"Drawer material unavailable: {error.HResult:X8}");
        }
    }
}
