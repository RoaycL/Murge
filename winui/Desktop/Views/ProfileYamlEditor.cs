using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

// The text box owns the entire source. The outline contains only source positions
// and counts, never a re-serialized YAML tree that could lose comments or aliases.
internal sealed partial class ProfileYamlEditor : Grid
{
    private readonly TextBox input = new()
    {
        AcceptsReturn = true, MaxLength = 0, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = Ui.Scale(13)
    };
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
        input.IsReadOnly = readOnly;
        AutomationProperties.SetName(input, L("YAML 文档"));
        AutomationProperties.SetName(outline, L("配置段落"));
        ScrollViewer.SetHorizontalScrollMode(input, ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        // Configure multiline input *before* assigning the document. WinUI uses
        // CR for paragraph breaks and selection offsets inside the control.
        var visible = Normalize(source.StartsWith('\ufeff') ? source[1..] : source);
        input.Text = visible.Replace('\n', '\r');
        initial = input.Text;
        if (Normalize(initial) != visible)
            throw new InvalidOperationException(L("未能完整载入配置。为防止覆盖原文，请使用外部编辑。"));

        RowSpacing = 8;
        ColumnSpacing = 12;
        ColumnDefinitions.Add(new() { Width = new GridLength(Ui.Scale(221)) });
        ColumnDefinitions.Add(new());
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
        input.TextChanged += (_, _) =>
        {
            if (!IsLoaded) return;
            revision++;
            targets = lines = [];
            outline.ItemsSource = null;
            problems.Children.Clear();
            status.Text = position.Text = "";
            debounce.Stop();
            debounce.Start();
        };
        debounce.Interval = TimeSpan.FromMilliseconds(source.Length > 200_000 ? 450 : 200);
        debounce.Tick += (_, _) => analysis = AnalyzeAsync();
        Loaded += (_, _) => analysis = AnalyzeAsync();
        Unloaded += (_, _) => { revision++; debounce.Stop(); };
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    internal string Document
    {
        get
        {
            string text = input.Text;
            if (text == initial) return original;
            var newline = original.Contains("\r\n") ? "\r\n" : original.Contains('\r') ? "\r" : "\n";
            var body = Normalize(text).Replace("\n", newline);
            return original.StartsWith('\ufeff') ? "\ufeff" + body : body;
        }
    }

    private void ShowPosition()
    {
        if (lines.Length == 0) return;
        int index = Array.BinarySearch(lines, input.SelectionStart);
        int current = index < 0 ? ~index : index + 1;
        position.Text = LF($"第 {current} 行，共 {lines.Length} 行");
    }

    private void Jump(int line)
    {
        if (lines.Length == 0) return;
        int offset = lines[Math.Clamp(line, 1, lines.Length) - 1];
        input.Focus(FocusState.Programmatic);
        input.Select(offset, 0);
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
        int current = revision;
        string text = input.Text;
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

    internal static async Task CheckAsync()
    {
        var source = "\ufeff# [\r\n\"proxy-groups\": []\r\nrules:\r\n" + string.Concat(Enumerable.Repeat("  - MATCH,DIRECT\r\n", 4000)) + "dns: {}\r\n";
        var editor = new ProfileYamlEditor(source, "");
        await editor.AnalyzeAsync();
        if (editor.Document != source || !editor.targets.SequenceEqual(new[] { 2, 3, 4004 }) ||
            !editor.input.Text.AsSpan(editor.lines[4003]).StartsWith("dns: {}"))
            throw new InvalidOperationException("YAML outline or multiline input lost the tail of a large profile.");
        editor.input.Text += "port: 7890\r";
        if (editor.Document != source + "port: 7890\r\n")
            throw new InvalidOperationException("Editing a YAML profile changed its newline convention.");
    }
}
