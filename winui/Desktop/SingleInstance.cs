using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Client;

internal static class SingleInstance
{
    private static EventWaitHandle? _activation;
    private static RegisteredWaitHandle? _listener;

    // Creating one named event both elects the owner and queues manual launches
    // that arrive before the first window has finished applying silent startup.
    internal static bool Start()
    {
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset,
            $"{Core.ProductName()}.Desktop.Activate",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out var first);
        if (first)
        {
            _activation = signal;
            return true;
        }
        using (signal)
        {
            if (!Environment.GetCommandLineArgs().Skip(1).Contains("--hidden")) signal.Set();
        }
        return false;
    }

    internal static void Listen(MainWindow window)
    {
        if (_activation == null || _listener != null) return;
        var queue = window.DispatcherQueue;
        _listener = ThreadPool.RegisterWaitForSingleObject(_activation,
            (_, _) => queue.TryEnqueue(() => window.Receive("reveal")), null, Timeout.Infinite, false);
    }

    // The backend has already finished restoring the network and closing its
    // services. Release the wait registration before launching the replacement.
    [DoesNotReturn]
    internal static void Restart()
    {
        try
        {
            using var done = new ManualResetEvent(false);
            if (_listener?.Unregister(done) == true && !done.WaitOne(TimeSpan.FromSeconds(3)))
                throw new InvalidOperationException(L("等待旧实例退出超时。"));
            _activation?.Dispose();
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException(L("无法确定应用路径。"));
            using var child = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })
                ?? throw new InvalidOperationException(L("未能启动新的应用进程。"));
        }
        catch (Exception error)
        {
            MessageBoxW(IntPtr.Zero, LF($"请手动重新打开应用。\n{error.Message}"), L("重新启动失败"), 0x30);
            Environment.Exit(1);
        }
        Environment.Exit(0);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
