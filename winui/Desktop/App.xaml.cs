using Microsoft.UI.Xaml;

namespace Client;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.ElementAtOrDefault(1) == SubscriptionLink.Flag &&
            (args.Length != 3 || !args[2].StartsWith("murge://", StringComparison.OrdinalIgnoreCase)))
            Environment.Exit(2);
        if (args.ElementAtOrDefault(1) == "--restore-system-proxy")
            Environment.Exit(Core.Installer());
        string? link = args.ElementAtOrDefault(1) == SubscriptionLink.Flag ? args[2] : null;
        if (!Smoke.Enabled && !SingleInstance.Start(link)) Environment.Exit(0);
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
            if (!Smoke.Enabled && Environment.GetCommandLineArgs().Skip(1).Contains("--hidden"))
                _window.StartHidden();
            else
                _window.Activate();
        }
        catch (Exception error)
        {
            Smoke.Record($"Window startup failed: {error}");
            throw;
        }
    }
}
