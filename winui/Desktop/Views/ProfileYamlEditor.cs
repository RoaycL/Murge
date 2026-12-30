using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace Client.Views;

// The text box owns the entire source. The outline contains only source positions
// and counts, never a re-serialized YAML tree that could lose comments or aliases.
// A RichEditBox is used only to color the text: formatting never reaches Document,
// and the box's own undo history (which would record the coloring) is replaced by
// a plain-text history kept here.
internal sealed partial class ProfileYamlEditor : Grid
{
    private readonly RichEditBox input = new()
    {
        AcceptsReturn = true, MaxLength = 0, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = Ui.Scale(13),
        ClipboardCopyFormat = RichEditClipboardFormat.PlainText,
        DisabledFormattingAccelerators = DisabledFormattingAccelerators.All,
        SelectionFlyout = null
    };
    private readonly record struct Edit(int Start, string Removed, string Inserted, long At);
    private readonly Stack<Edit> undo = new();
    private readonly Stack<Edit> redo = new();
    private readonly DispatcherTimer painter = new() { Interval = TimeSpan.FromMilliseconds(15) };
    private readonly bool finalMark;
    private readonly bool readOnly;
    private Color[] palette = [];
    private string shadow = "";
    private int painted;
    private bool composing;
    private readonly TextBlock status = Label("", true);
    private readonly TextBlock position = Label("", true);
    private readonly ListView outline = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly StackPanel problems = new() { Spacing = 4 };
    private readonly DispatcherTimer debounce = new();
    private readonly string original;
    private readonly string initial;
    private readonly string id;
    private int[] lines = [];
    private int[] targets = [];
    private int revision;
    private Task analysis = Task.CompletedTask;

    internal ProfileYamlEditor(string source, string profileId, bool readOnly = false)
    {
        original = source;
        id = profileId;
        this.readOnly = readOnly;
        AutomationProperties.SetName(input, L("YAML 文档"));
        AutomationProperties.SetName(outline, L("配置段落"));
        ScrollViewer.SetHorizontalScrollMode(input, ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        // Configure multiline input *before* assigning the document. WinUI uses
        // CR for paragraph breaks and selection offsets inside the control.
        var visible = Normalize(source.StartsWith('\ufeff') ? source[1..] : source);
        // RichEdit always ends its story with a paragraph mark. Probe it once instead of
        // guessing, so a profile that ends with a newline keeps exactly that newline.
        input.Document.SetText(TextSetOptions.None, "x");
        input.Document.GetText(TextGetOptions.None, out var probe);
        finalMark = probe == "x\r";
        input.Document.SetText(TextSetOptions.None, visible.Replace('\n', '\r'));
        input.Document.ClearUndoRedoHistory();
        input.IsReadOnly = readOnly;
        initial = shadow = ReadText();
        if (Normalize(initial) != visible)
            throw new InvalidOperationException(L("未能完整载入配置。为防止覆盖原文，请使用外部编辑。"));

        RowSpacing = 8;
        ColumnSpacing = 12;
        ColumnDefinitions.Add(new() { MaxWidth = Ui.Scale(221) });
        ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new());
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        var check = ActionButton(L("检查配置"), ValidateAsync);
        var toolbar = Dashboard.Line(position, check);
        var errors = ScrollContent(problems, 104);
        SetColumn(toolbar, 1);
        SetRow(input, 1);
        SetColumn(input, 1);
        SetRow(outline, 1);
        SetRow(errors, 2);
        SetColumnSpan(errors, 2);
        Children.Add(status);
        Children.Add(toolbar);
        Children.Add(outline);
        Children.Add(input);
        Children.Add(errors);

        outline.SelectionChanged += (_, _) =>
        {
            int index = outline.SelectedIndex;
            if (index >= 0 && index < targets.Length)
            {
                Jump(targets[index]);
                outline.SelectedIndex = -1;
            }
        };
        input.SelectionChanged += (_, _) => ShowPosition();
        input.TextChanged += (_, _) => { if (!composing) Sync(true); };
        input.TextCompositionStarted += (_, _) => composing = true;
        input.TextCompositionEnded += (_, _) => { composing = false; Sync(true); };
        input.PreviewKeyDown += OnKey;
        input.Paste += OnPaste;
        painter.Tick += (_, _) => PaintNext();
        debounce.Interval = TimeSpan.FromMilliseconds(source.Length > 200_000 ? 450 : 200);
        debounce.Tick += (_, _) => analysis = AnalyzeAsync();
        Loaded += (_, _) =>
        {
            Ui.Window.AppearanceChanged += Repaint;
            Repaint();
            analysis = AnalyzeAsync();
        };
        Unloaded += (_, _) =>
        {
            Ui.Window.AppearanceChanged -= Repaint;
            revision++;
            debounce.Stop();
            painter.Stop();
        };
    }

    private string ReadText()
    {
        input.Document.GetText(TextGetOptions.None, out var text);
        return finalMark && text.EndsWith('\r') ? text[..^1] : text;
    }

    private int Caret => input.Document.Selection.StartPosition;

    // Reconciles the plain-text copy with the box after any change, records the edit
    // and recolors only the lines it touched. Formatting-only changes find no difference.
    private void Sync(bool record)
    {
        string text = ReadText();
        if (text == shadow) return;
        int prefix = text.AsSpan().CommonPrefixLength(shadow);
        int suffix = 0, limit = Math.Min(text.Length, shadow.Length) - prefix;
        while (suffix < limit && text[text.Length - 1 - suffix] == shadow[shadow.Length - 1 - suffix]) suffix++;
        string removed = shadow.Substring(prefix, shadow.Length - prefix - suffix);
        string inserted = text.Substring(prefix, text.Length - prefix - suffix);
        if (record) Remember(new(prefix, removed, inserted, Environment.TickCount64));
        shadow = text;
        if (painted > prefix) painted = Math.Max(prefix, painted + inserted.Length - removed.Length);
        Paint(prefix, prefix + inserted.Length);
        input.Document.ClearUndoRedoHistory();
        if (!IsLoaded) return;
        revision++;
        targets = lines = [];
        outline.ItemsSource = null;
        problems.Children.Clear();
        status.Text = position.Text = "";
        debounce.Stop();
        debounce.Start();
    }

    private void Remember(Edit edit)
    {
        redo.Clear();
        if (undo.TryPeek(out var last) && edit.At - last.At < 1000 && !edit.Inserted.Contains('\r') && !last.Inserted.Contains('\r'))
        {
            // Coalesce continuous typing and continuous backspacing into one step.
            if (last.Removed.Length == 0 && edit.Removed.Length == 0 && last.Start + last.Inserted.Length == edit.Start)
            {
                undo.Pop();
                undo.Push(last with { Inserted = last.Inserted + edit.Inserted, At = edit.At });
                return;
            }
            if (last.Inserted.Length == 0 && edit.Inserted.Length == 0 && edit.Start + edit.Removed.Length == last.Start)
            {
                undo.Pop();
                undo.Push(last with { Start = edit.Start, Removed = edit.Removed + last.Removed, At = edit.At });
                return;
            }
        }
        undo.Push(edit);
        if (undo.Count > 500)
        {
            var kept = undo.Take(400).Reverse().ToArray();
            undo.Clear();
            foreach (var item in kept) undo.Push(item);
        }
    }

    // History steps pass record: false; any other replacement is an edit to remember.
    private void Replace(int start, int length, string text, bool record = true)
    {
        input.Document.GetRange(start, start + length).SetText(TextSetOptions.None, text);
        input.Document.Selection.SetRange(start + text.Length, start + text.Length);
        Sync(record);
    }

    private bool Undo()
    {
        Sync(true);
        if (readOnly || !undo.TryPop(out var edit)) return false;
        Replace(edit.Start, edit.Inserted.Length, edit.Removed, false);
        redo.Push(edit);
        return true;
    }

    private bool Redo()
    {
        Sync(true);
        if (readOnly || !redo.TryPop(out var edit)) return false;
        Replace(edit.Start, edit.Removed.Length, edit.Inserted, false);
        undo.Push(edit);
        return true;
    }

    private void Insert(string text)
    {
        var selection = input.Document.Selection;
        selection.SetText(TextSetOptions.None, text);
        selection.Collapse(false);
        Sync(true);
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (readOnly) return;
        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift), alt = Down(VirtualKey.Menu);
        if (ctrl && !alt && e.Key == VirtualKey.Z) { (shift ? (Func<bool>)Redo : Undo)(); e.Handled = true; }
        else if (ctrl && !alt && !shift && e.Key == VirtualKey.Y) { Redo(); e.Handled = true; }
        // YAML forbids tabs in indentation.
        else if (!ctrl && !alt && !shift && e.Key == VirtualKey.Tab) { Insert("  "); e.Handled = true; }
    }

    // Paste plain text only, so no font, color or object from another app enters the box.
    private async void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        if (readOnly) return;
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text)) return;
            var text = await content.GetTextAsync();
            Insert(Normalize(text).Replace('\n', '\r'));
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
    }

    private static Color Mix(Color a, Color b, double amount) => Color.FromArgb(255,
        (byte)Math.Round(a.R * amount + b.R * (1 - amount)),
        (byte)Math.Round(a.G * amount + b.G * (1 - amount)),
        (byte)Math.Round(a.B * amount + b.B * (1 - amount)));

    private static Color[] Palette()
    {
        static Color Brush(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;
        var text = Brush("TextFillColorPrimaryBrush");
        var muted = Brush("TextFillColorSecondaryBrush");
        // Indexed by YamlToken, then plain text. High contrast paints these brushes with one ink.
        return
        [
            Brush("AccentTextFillColorPrimaryBrush"), Mix(Brush("ProfileGreen"), text, .72), Brush("UploadBrush"),
            Brush("SectionBrush"), Brush("DownloadBrush"), muted, muted, text
        ];
    }

    // Colors the whole document a few hundred lines per tick, from the top, so a large
    // profile opens at once; edits recolor their own lines synchronously in Sync.
    private void Repaint()
    {
        palette = Palette();
        painted = 0;
        PaintNext();
        if (painted < shadow.Length) painter.Start();
    }

    private void PaintNext()
    {
        if (palette.Length == 0 || painted >= shadow.Length) { painter.Stop(); return; }
        int start = painted == 0 ? 0 : shadow.LastIndexOf('\r', Math.Min(painted, shadow.Length) - 1) + 1;
        int end = start;
        for (int count = 0; count < 400 && end >= 0 && end < shadow.Length; count++) end = shadow.IndexOf('\r', end + 1);
        end = end < 0 ? shadow.Length : end;
        Paint(start, end);
        painted = end + 1;
        if (painted >= shadow.Length) painter.Stop();
    }

    // Recolors every line that intersects [from, to].
    private void Paint(int from, int to)
    {
        if (palette.Length == 0) return;
        var document = input.Document;
        var spans = new List<YamlHighlight.Span>();
        int line = from == 0 ? 0 : shadow.LastIndexOf('\r', Math.Min(from, shadow.Length) - 1) + 1;
        document.BatchDisplayUpdates();
        // A read-only RichEditBox rejects programmatic formatting too.
        if (readOnly) input.IsReadOnly = false;
        try
        {
            while (line <= to && line <= shadow.Length)
            {
                int next = shadow.IndexOf('\r', line);
                int stop = next < 0 ? shadow.Length : next;
                spans.Clear();
                YamlHighlight.Line(shadow[line..stop], line, spans);
                if (stop > line) document.GetRange(line, stop).CharacterFormat.ForegroundColor = palette[^1];
                foreach (var span in spans)
                    if (palette[(int)span.Kind] != palette[^1])
                        document.GetRange(span.Start, span.Start + span.Length).CharacterFormat.ForegroundColor = palette[(int)span.Kind];
                if (next < 0) break;
                line = next + 1;
            }
        }
        finally
        {
            if (readOnly) input.IsReadOnly = true;
            document.ApplyDisplayUpdates();
        }
        document.ClearUndoRedoHistory();
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    internal string Document
    {
        get
        {
            Sync(true);
            string text = shadow;
            if (text == initial) return original;
            var newline = original.Contains("\r\n") ? "\r\n" : original.Contains('\r') ? "\r" : "\n";
            var body = Normalize(text).Replace("\n", newline);
            return original.StartsWith('\ufeff') ? "\ufeff" + body : body;
        }
    }

    private void ShowPosition()
    {
        if (lines.Length == 0) return;
        int index = Array.BinarySearch(lines, Caret);
        int current = index < 0 ? ~index : index + 1;
        position.Text = LF($"第 {current} 行，共 {lines.Length} 行");
    }

    private void Jump(int line)
    {
        if (lines.Length == 0) return;
        int offset = lines[Math.Clamp(line, 1, lines.Length) - 1];
        input.Focus(FocusState.Programmatic);
        input.Document.Selection.SetRange(offset, offset);
        input.Document.Selection.ScrollIntoView(PointOptions.None);
    }

    private void ShowResult(JsonElement result, bool validated)
    {
        bool ok = result.Bool("ok");
        status.Text = validated ? (ok ? L("校验通过") : L("校验未通过"))
            : (ok ? L("YAML 语法正确") : L("YAML 语法错误"));
        status.Foreground = (Brush)Application.Current.Resources[ok ? "ProfileGreen" : "SystemFillColorCriticalBrush"];
        problems.Children.Clear();
        foreach (var issue in result.Get("issues").Rows().Take(20))
        {
            int line = (int)issue.Int("line");
            var message = Label(issue.Str("message"));
            if (line <= 0) { problems.Children.Add(message); continue; }
            var jump = Dashboard.Quiet(LF($"第 {line} 行  "), () => { Jump(line); return Task.CompletedTask; });
            if (issue.Str("severity") == "error")
                jump.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
            problems.Children.Add(Dashboard.Line(message, jump));
        }
    }

    private async Task AnalyzeAsync()
    {
        debounce.Stop();
        Sync(true);
        int current = revision;
        string text = shadow;
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (text[i] is '\r' or '\n') starts.Add(i + 1);
        }
        lines = starts.ToArray();
        ShowPosition();
        try
        {
            var result = await Call("winui:yaml-outline", Normalize(text));
            if (revision != current) return;
            var sections = result.Get("sections").Rows().ToArray();
            targets = sections.Select(s => (int)s.Int("line")).ToArray();
            outline.ItemsSource = sections.Select(s =>
                $"{s.Int("line")}   {s.Str("key")}" + (s.Get("count").ValueKind == JsonValueKind.Number ? $"  ·  {s.Int("count")}" : "")).ToArray();
            ShowResult(result, false);
        }
        catch (Exception error) { if (revision == current) ShowError(error); }
    }

    private void ShowError(Exception error)
    {
        status.Text = L("校验未通过");
        status.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        problems.Children.Clear();
        problems.Children.Add(Label(error.Message));
    }

    private async Task ValidateAsync()
    {
        int current = revision;
        if (debounce.IsEnabled) analysis = AnalyzeAsync();
        await analysis;
        if (current != revision) return;
        try
        {
            string text = Document;
            var result = id.Length == 0 ? await Call("profiles:validate", text) : await Call("profiles:validate", text, id);
            if (revision == current) ShowResult(result, true);
        }
        catch (Exception error) { if (revision == current) ShowError(error); }
    }

    internal async Task CheckMountedAsync(AppDialog dialog, bool readOnly, string source, Func<string, Task> capture)
    {
        var window = Ui.Window;
        await window.WaitForViewAsync(() => input.IsLoaded && targets.Length > 1 && outline.Items.Count == targets.Length,
            "The mounted YAML document has no outline.");
        await window.WaitForViewAsync(() => palette.Length > 0 && !painter.IsEnabled, "The YAML document was not colored.");
        CheckColors();
        var close = MainWindow.Descendants<Button>(dialog).Single(b => b.Content as string == L(readOnly ? "关闭" : "取消"));
        var check = MainWindow.Descendants<Button>(this).Single(b => b.Content as string == L("检查配置"));
        Windows.Foundation.Rect Bounds(FrameworkElement view)
        {
            var rect = view.TransformToVisual(dialog.Panel).TransformBounds(new(0, 0, view.ActualWidth, view.ActualHeight));
            if (rect.Width <= 0 || rect.Height <= 0 || rect.Left < -1 || rect.Top < -1 ||
                rect.Right > dialog.Panel.ActualWidth + 1 || rect.Bottom > dialog.Panel.ActualHeight + 1)
                throw new InvalidOperationException($"YAML {view.GetType().Name} outside dialog: {rect}.");
            return rect;
        }
        var text = Bounds(input);
        var footer = Bounds(close);
        if (input.IsReadOnly != readOnly || Document != source || !input.AcceptsReturn ||
            Bounds(outline).Right > text.Left || Bounds(check).Bottom > text.Top || text.Bottom > footer.Top ||
            dialog.Accept.Visibility != (readOnly ? Visibility.Collapsed : Visibility.Visible) ||
            !readOnly && Bounds(dialog.Accept).Left < footer.Right)
            throw new InvalidOperationException("Profile text, outline or actions are missing, clipped or overlapping.");
        await capture(readOnly ? "viewer" : "editor");
        int tail = lines[targets[^1] - 1];
        outline.SelectedIndex = targets.Length - 1;
        await window.WaitForViewAsync(() => Caret == tail && shadow.AsSpan(tail).StartsWith("rules:"),
            "Cannot navigate to the last section of the mounted YAML document.");
        if (!readOnly)
        {
            Replace(shadow.Length, 0, "\r# discard fixture");
            if (Normalize(Document) != Normalize(source) + "\n# discard fixture")
                throw new InvalidOperationException("A mounted YAML edit truncated the profile.");
            CheckColors();
        }
        MainWindow.InvokeSmokeButton(close);
        if (readOnly) return;
        Button? Discard() => MainWindow.Descendants<InfoBar>(dialog)
            .SingleOrDefault(b => b.IsOpen && b.Severity == InfoBarSeverity.Warning)?.ActionButton as Button;
        await window.WaitForViewAsync(() => Discard() is { IsLoaded: true, ActualWidth: > 0 },
            "The YAML editor did not guard unsaved changes.");
        var discard = Discard()!;
        Bounds(discard);
        MainWindow.InvokeSmokeButton(discard);
    }

    // Verifies that the box shows each token in its color, not just that spans exist.
    private void CheckColors()
    {
        var spans = new List<YamlHighlight.Span>();
        for (int line = 0, count = 0; count < 40 && line <= shadow.Length; count++)
        {
            int next = shadow.IndexOf('\r', line);
            int stop = next < 0 ? shadow.Length : next;
            YamlHighlight.Line(shadow[line..stop], line, spans);
            if (next < 0) break;
            line = next + 1;
        }
        // The last line is checked too: the mounted edit appends a comment there.
        int last = shadow.LastIndexOf('\r') + 1;
        if (last > 0) YamlHighlight.Line(shadow[last..], last, spans);
        if (!spans.Any(span => span.Kind == YamlToken.Key))
            throw new InvalidOperationException("The YAML fixture has no mapping key to color.");
        foreach (var span in spans)
        {
            var color = input.Document.GetRange(span.Start, span.Start + 1).CharacterFormat.ForegroundColor;
            if (color != palette[(int)span.Kind])
                throw new InvalidOperationException($"YAML {span.Kind} at {span.Start} is {color}, expected {palette[(int)span.Kind]}.");
        }
    }

    internal static async Task CheckAsync()
    {
        var source = "\ufeff# [\r\n\"proxy-groups\": []\r\nrules:\r\n" + string.Concat(Enumerable.Repeat("  - MATCH,DIRECT\r\n", 4000)) + "dns: {}\r\n";
        YamlHighlight.Check();
        var editor = new ProfileYamlEditor(source, "");
        await editor.AnalyzeAsync();
        if (editor.Document != source || !editor.targets.SequenceEqual(new[] { 2, 3, 4004 }) ||
            !editor.shadow.AsSpan(editor.lines[4003]).StartsWith("dns: {}"))
            throw new InvalidOperationException("YAML outline or multiline input lost the tail of a large profile.");
        editor.palette = Palette();
        while (editor.painted < editor.shadow.Length) editor.PaintNext();
        editor.Replace(editor.shadow.Length, 0, "port: 7890\r");
        if (editor.Document != source + "port: 7890\r\n")
            throw new InvalidOperationException("Editing a YAML profile changed its newline convention.");
        editor.CheckColors();
        if (!editor.Undo() || editor.Document != source)
            throw new InvalidOperationException("YAML undo did not restore the profile.");
        if (!editor.Redo() || editor.Document != source + "port: 7890\r\n")
            throw new InvalidOperationException("YAML redo did not reapply the edit.");
        if (editor.input.Document.CanUndo())
            throw new InvalidOperationException("YAML coloring entered the text box's own undo history.");
        foreach (var text in new[] { "", "a: 1", "a: 1\n", "a: 1\n\n" })
            if (new ProfileYamlEditor(text, "").Document != text)
                throw new InvalidOperationException("The YAML editor changed the end of a document.");
    }
}
