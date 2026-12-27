using Microsoft.UI.Xaml;

namespace Client;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        if (Environment.GetCommandLineArgs().Skip(1).Contains("--restore-system-proxy"))
            Environment.Exit(Core.Installer());
        if (!Smoke.Enabled && !SingleInstance.Start()) Environment.Exit(0);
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
