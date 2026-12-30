using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client;

// The default templates pin single-line text to the top padding. Once a field
// is taller than its line, the text sits above the labels and selectors beside it.
public static class Fields
{
    public static readonly DependencyProperty CenteredProperty = DependencyProperty.RegisterAttached(
        "Centered", typeof(bool), typeof(Fields), new PropertyMetadata(false, CenteredChanged));

    public static bool GetCentered(DependencyObject field) => (bool)field.GetValue(CenteredProperty);
    public static void SetCentered(DependencyObject field, bool value) => field.SetValue(CenteredProperty, value);

    private static void CenteredChanged(DependencyObject field, DependencyPropertyChangedEventArgs args)
    {
        if (field is not Control control) return;
        control.Loaded -= Center;
        if ((bool)args.NewValue) control.Loaded += Center;
    }

    private static void Center(object sender, RoutedEventArgs args)
    {
        var control = (Control)sender;
        if (control is TextBox { AcceptsReturn: true }) return;
        control.ApplyTemplate();
        foreach (var part in MainWindow.Descendants<FrameworkElement>(control).ToArray())
            if (part.Name is "ContentElement" or "PlaceholderTextContentPresenter")
                part.VerticalAlignment = VerticalAlignment.Center;
    }
}
