using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace Client;

// Keep backdrop filtering separate from the tint. An acrylic over the entire
// window adds a second luminosity layer and washes out the underlying page.
internal sealed partial class DrawerShade : Grid
{
    private readonly Border backdrop = new();

    internal DrawerShade()
    {
        IsHitTestVisible = false;
        Children.Add(backdrop);
        Children.Add(new Border { Background = (Brush)Application.Current.Resources["DrawerShade"] });
        Loaded += (_, _) =>
        {
            Ui.Window.AppearanceChanged += UpdateBlur;
            UpdateBlur();
        };
        Unloaded += (_, _) =>
        {
            Ui.Window.AppearanceChanged -= UpdateBlur;
            ElementCompositionPreview.SetElementChildVisual(backdrop, null);
        };
    }

    private void UpdateBlur()
    {
        if (!Ui.Window.BlurBehindDrawers)
        {
            ElementCompositionPreview.SetElementChildVisual(backdrop, null);
            return;
        }
        if (ElementCompositionPreview.GetElementChildVisual(backdrop) != null) return;
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(backdrop).Compositor;
            using var blur = new GaussianBlurEffect
            {
                BlurAmount = 3, BorderMode = EffectBorderMode.Hard,
                Source = new CompositionEffectSourceParameter("Behind")
            };
            using var factory = compositor.CreateEffectFactory(blur);
            var brush = factory.CreateBrush();
            brush.SetSourceParameter("Behind", compositor.CreateBackdropBrush());
            var layer = compositor.CreateSpriteVisual();
            layer.RelativeSizeAdjustment = System.Numerics.Vector2.One;
            layer.Brush = brush;
            ElementCompositionPreview.SetElementChildVisual(backdrop, layer);
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            // The single solid shade still works on systems without effects.
            System.Diagnostics.Debug.WriteLine($"Drawer backdrop unavailable: {error.HResult:X8}");
        }
    }
}
