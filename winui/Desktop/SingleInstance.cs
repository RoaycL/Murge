using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Client;

internal static class SingleInstance
{
    private static EventWaitHandle? _activation;
    private static RegisteredWaitHandle? _listener;
    private static string? _launchLink;
    private static CancellationTokenSource? _links;

    // Creating one named event both elects the owner and queues manual launches
    // that arrive before the first window has finished applying silent startup.
    internal static bool Start(string? link)
    {
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset,
            $"{Core.ProductName()}.Desktop.Activate",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out var first);
        if (first)
        {
            _activation = signal;
            _launchLink = link;
            return true;
        }
        using (signal)
        {
            if (link != null)
            {
                if (!Task.Run(() => ForwardAsync(link)).GetAwaiter().GetResult())
                {
                    signal.Set();
                    MessageBoxW(IntPtr.Zero, L("无法传递订阅链接，请在配置页手动导入。"), L("网页订阅导入"), 0x30);
                }
            }
            else if (!Environment.GetCommandLineArgs().Skip(1).Contains("--hidden")) signal.Set();
        }
        return false;
    }

    internal static void Listen(MainWindow window)
    {
        if (_activation == null || _listener != null) return;
        var queue = window.DispatcherQueue;
        _listener = ThreadPool.RegisterWaitForSingleObject(_activation,
            (_, _) => queue.TryEnqueue(() => window.Receive("reveal")), null, Timeout.Infinite, false);
        try
        {
            if (SubscriptionLinks.Enabled) ListenForLinks();
            if (_launchLink != null) SubscriptionLinks.Enqueue(_launchLink);
        }
        catch (Exception)
        {
            window.Report(new InvalidOperationException(L("无法接收订阅链接，请检查当前用户的协议关联。")), L("网页订阅导入"));
        }
        finally { _launchLink = null; }
    }

    // No temporary files, clipboard or broadcast window messages. Only
    // processes under this user's current login session share the endpoint.
    private static string LinkPipe()
    {
        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return $"Murge.Subscription.{user.User?.Value}.{process.SessionId}";
    }

    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;
    private static async Task<bool> ForwardAsync(string link)
    {
        try
        {
            if (!SubscriptionLinks.Enabled || Encoding.UTF8.GetByteCount(link) is 0 or > SubscriptionLink.MaxBytes)
                return false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var client = new NamedPipeClientStream(".", LinkPipe(), PipeDirection.InOut, Options,
                TokenImpersonationLevel.Identification);
            await client.ConnectAsync(timeout.Token);
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid)) return false;
            using var server = Process.GetProcessById((int)pid);
            if (!string.Equals(server.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return false;
            await client.WriteAsync(Encoding.UTF8.GetBytes(link), timeout.Token);
            byte[] reply = new byte[1];
            return await client.ReadAsync(reply, timeout.Token) == 1 && reply[0] == 1;
        }
        catch (Exception) { return false; } // An error can include the command line.
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle handle, out uint pid);

    private static NamedPipeServerStream CreateLinkPipe() => new(LinkPipe(), PipeDirection.InOut, 1,
        PipeTransmissionMode.Message, Options, SubscriptionLink.MaxBytes, 1);

    internal static void ListenForLinks()
    {
        if (_links != null) return;
        var pipe = CreateLinkPipe();
        _links = new CancellationTokenSource();
        _ = ListenAsync(pipe, _links.Token);
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        var buffer = new byte[SubscriptionLink.MaxBytes];
        try
        {
            while (true)
            {
                // Use a fresh endpoint after each client. A client that closes
                // before the ACK can leave a reusable stream in Broken state.
                using (pipe)
                {
                    await pipe.WaitForConnectionAsync(stop);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        int count = await pipe.ReadAsync(buffer, timeout.Token);
                        bool accepted = !stop.IsCancellationRequested && count > 0 && pipe.IsMessageComplete &&
                            SubscriptionLinks.Enqueue(Encoding.UTF8.GetString(buffer, 0, count));
                        await pipe.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, timeout.Token);
                        await pipe.ReadAsync(buffer.AsMemory(0, 1), timeout.Token); // Client closes after ACK.
                    }
                    catch (Exception error) when (error is IOException or OperationCanceledException)
                    {
                        // A disconnected or stalled sender cannot block the next one.
                    }
                    finally { Array.Clear(buffer); }
                }
                if (stop.IsCancellationRequested) break;
                pipe = CreateLinkPipe();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception)
        {
            if (stop.IsCancellationRequested) return;
            StopLinks();
            Ui.Window.Report(new InvalidOperationException(L("无法接收订阅链接，请检查当前用户的协议关联。")), L("网页订阅导入"));
        }
    }

    internal static void StopLinks()
    {
        _links?.Cancel();
        _links?.Dispose();
        _links = null;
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
            StopLinks();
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
