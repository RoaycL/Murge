using Microsoft.UI.Xaml;

namespace Client;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        if (Smoke.Enabled)
        {
            Smoke.Record("Loading App.xaml");
            UnhandledException += (_, args) => Smoke.Record($"WinUI: {args.Message}\n{args.Exception}");
            AppDomain.CurrentDomain.UnhandledException += (_, args) => Smoke.Record($"CLR: {args.ExceptionObject}");
        }
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Smoke.Record("Creating main window");
            _window = new MainWindow();
            Smoke.Record("Activating main window");
            _window.Activate();
        }
        catch (Exception error)
        {
            Smoke.Record($"Window startup failed: {error}");
            throw;
        }
    }
}

internal static class Smoke
{
    public static readonly string? Command = Environment.GetCommandLineArgs().ElementAtOrDefault(1);
    private static readonly string? Result = GetResultFile();
    public static bool Enabled => Result != null;

    private static string? GetResultFile()
    {
        if (Command is not ("--smoke-test" or "--smoke-live")) return null;
        var data = Environment.GetEnvironmentVariable("APPDATA");
        var path = Environment.GetEnvironmentVariable("DESKTOP_SMOKE_RESULT");
        return data != null && Path.IsPathFullyQualified(data) && path == Path.Combine(data, "smoke-result.txt")
            ? path : null;
    }

    public static void Record(string text)
    {
        if (Result != null) File.WriteAllText(Result, text);
    }
}
