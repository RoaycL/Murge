using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Client;

// In-window dialogs share the same typography, surface and right-aligned
// actions as the profile editor. The body scrolls independently of the footer.
internal sealed partial class AppDialog : Grid
{
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Button close;
    private readonly Button cancel;
    private readonly Grid layout;
    private readonly TextBlock heading;
    internal TextBlock Subtitle { get; } = Ui.Label("", true);
    private bool pending;
    internal Button Accept { get; }
    internal Border Panel { get; }
    internal Control? InitialFocus { get; set; }
    internal Func<bool>? CanCancel { get; set; }
    internal Func<Task<bool>>? Apply { get; set; }
    internal string CloseButtonText { set => cancel.Content = value; }
    internal string TitleText
    {
        set
        {
            heading.Text = value;
            AutomationProperties.SetName(Panel, value);
            ToolTipService.SetToolTip(heading, heading.IsTextTrimmed ? value : null);
        }
    }

    internal AppDialog(string title, FrameworkElement content, string action, double width)
    {
        Language = Locale.LanguageTag;
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        var shade = new Border { Background = (Brush)Application.Current.Resources["DialogShade"] };
        Children.Add(shade);

        heading = Views.Dashboard.Heading(title);
        heading.FontSize = Ui.Scale(20);
        // A user-supplied profile name may span the entire compact window.
        // Keep both the body and the commands reachable without losing the name.
        heading.MaxLines = 2;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        heading.IsTextTrimmedChanged += (_, _) =>
            ToolTipService.SetToolTip(heading, heading.IsTextTrimmed ? heading.Text : null);
        close = Views.Dashboard.Quiet(L("关闭"), Cancel, "\uE711");
        StyleDismiss(close);
        ((FontIcon)close.Content).FontSize = 14;
        cancel = ActionButton(action.Length == 0 ? L("关闭") : L("取消"), Cancel);
        Accept = ActionButton(action, SubmitAsync, true);
        Accept.Visibility = action.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var footer = ActionRow(cancel, Accept);
        if (content is TextBox { AcceptsReturn: true, Height: > 0 } text)
        {
            text.MaxHeight = text.Height;
            text.Height = double.NaN;
        }
        if (content is ScrollViewer body)
        {
            // Keep the scroll bar in the panel's gutter, clear of the fields.
            body.Margin = new Thickness(0, 0, -14, 0);
            body.Padding = new Thickness(0, 0, 14, 0);
        }
        layout = new Grid
        {
            RowSpacing = 18,
            RowDefinitions = { new() { Height = GridLength.Auto }, new(), new() { Height = GridLength.Auto } },
            Children = { Views.Dashboard.Line(heading, close), content, footer }
        };
        Grid.SetRow(content, 1);
        Grid.SetRow(footer, 2);
        Panel = new Border
        {
            Background = (Brush)Application.Current.Resources["DesktopPopoverBrush"],
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
            Margin = new Thickness(24), Padding = new Thickness(20), MaxWidth = width,
            VerticalAlignment = VerticalAlignment.Center, Child = layout
        };
        AutomationProperties.SetName(Panel, title);
        AutomationProperties.SetIsDialog(Panel, true);
        Ui.Elevate(Panel);
        Children.Add(Panel);
        shade.Tapped += (_, e) =>
        {
            e.Handled = true;
            var point = e.GetPosition(Panel);
            if (point.X < 0 || point.Y < 0 || point.X >= Panel.ActualWidth || point.Y >= Panel.ActualHeight)
                Hide();
        };
        Loaded += (_, _) => (InitialFocus ?? cancel).Focus(FocusState.Programmatic);
        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape) return;
            e.Handled = true;
            Hide();
        };
    }

    // The native node editor and group wizard keep their navigation outside
    // the scrolling form. Retain the standard Escape, cancel and save handling.
    // Cancel stays beside the primary action. Only a wizard moves it to the
    // leading edge, where Back and Next take its place.
    internal void CustomizeEditor(FrameworkElement? headerAction = null, string? subtitle = null,
        FrameworkElement? leading = null, FrameworkElement? footerNote = null, Button? back = null, bool keepClose = false)
    {
        var header = (Grid)layout.Children[0];
        if (!keepClose) header.Children.Remove(close);
        if (headerAction != null)
        {
            SetColumn(headerAction, 1);
            headerAction.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(headerAction);
        }
        if (subtitle != null)
        {
            Subtitle.Text = subtitle;
            header.Children.Remove(heading);
            header.Children.Add(new StackPanel { Spacing = 4, Children = { heading, Subtitle } });
        }
        var actions = (ButtonRow)layout.Children[2];
        if (back != null)
        {
            actions.Children.Remove(cancel);
            actions.Children.Insert(0, back);
            leading = cancel;
        }
        layout.Children.Remove(actions);
        var footer = new Grid { ColumnSpacing = 10 };
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new());
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (leading != null) footer.Children.Add(leading);
        if (footerNote != null)
        {
            SetColumn(footerNote, 1);
            footer.Children.Add(footerNote);
        }
        SetRow(actions, 0);
        SetColumn(actions, 2);
        footer.Children.Add(actions);
        SetRow(footer, 2);
        layout.Children.Add(footer);
    }

    private Task Cancel() { Hide(); return Task.CompletedTask; }

    internal void Hide()
    {
        if (!pending && CanCancel?.Invoke() != false) result.TrySetResult(false);
    }

    internal async Task SubmitAsync()
    {
        if (pending || result.Task.IsCompleted || !Accept.IsEnabled || Accept.Visibility != Visibility.Visible) return;
        pending = true;
        close.IsEnabled = cancel.IsEnabled = false;
        try
        {
            if (Apply == null || await Apply()) result.TrySetResult(true);
        }
        finally
        {
            pending = false;
            close.IsEnabled = cancel.IsEnabled = true;
        }
    }

    internal async Task<bool> ShowAsync()
    {
        if (Ui.Window.ActiveDialog != null)
            throw new InvalidOperationException(L("请先关闭当前对话框。"));
        var owner = Ui.Window.Overlays;
        var origin = FocusManager.GetFocusedElement(owner.XamlRoot) as Control;
        owner.Children.Add(this);
        try { return await result.Task; }
        finally
        {
            owner.Children.Remove(this);
            Ui.Window.ResumePendingActions();
            if (origin is { IsLoaded: true, IsEnabled: true }) origin.Focus(FocusState.Programmatic);
        }
    }
}
