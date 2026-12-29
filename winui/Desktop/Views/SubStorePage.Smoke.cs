using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Client.Views;

internal sealed partial class SubStorePage
{
    // RenderTargetBitmap only captures the XAML shell. Capture the browser's
    // separate surface before switching the shell to its service controls.
    internal async Task CaptureLocalAsync(string suffix)
    {
        if (!Smoke.Enabled || Smoke.Command != "--smoke-host" || frame.Child is not WebView2 view) return;
        var core = view.CoreWebView2;
        if (core == null) throw new InvalidOperationException("The local service has no WebView2.");
        for (int attempt = 0; attempt < 60; attempt++)
        {
            if (loadError.IsOpen) throw new InvalidOperationException(loadError.Message);
            if (await core.ExecuteScriptAsync("document.readyState === 'complete' && !!document.querySelector('#app')?.innerText.trim()") == "true")
            {
                await Task.Delay(250);
                using var file = File.Create(Smoke.ScreenshotPath($"substore{suffix}-local"));
                using var stream = file.AsRandomAccessStream();
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                ShowService(true);
                UpdateLayout();
                return;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException("The running local Sub-Store frontend did not render any content.");
    }

    // WebView2 can open an idle connection before sending the request on another.
    // Wait for request bytes before committing the fixture to a particular socket.
    private static async Task<TcpClient> AcceptRequestAsync(TcpListener server, CancellationToken token)
    {
        var clients = new List<TcpClient>();
        try
        {
            while (true)
            {
                if (clients.Count == 0 || server.Pending())
                    clients.Add(await server.AcceptTcpClientAsync(token));
                if (clients.Find(c => c.Available > 0) is { } ready)
                {
                    clients.Remove(ready);
                    return ready;
                }
                await Task.Delay(10, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new TimeoutException($"No Sub-Store request bytes on {clients.Count} accepted connections.");
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    // Only the local HTTP response is simulated. Use the installed app's real
    // WebView2, data directory, service URL and view switching code.
    internal async Task CheckLocalPageAsync()
    {
        if (!Smoke.Enabled) throw new InvalidOperationException();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        var state = JsonSerializer.SerializeToElement(new { enabled = true, phase = "running", port });
        var origin = new Uri($"http://127.0.0.1:{port}");
        if (SameService(origin, "https://example.invalid") || SameService(origin, $"http://127.0.0.1:{port + 1}") ||
            SameService(origin, $"http://127.0.0.1.example.invalid:{port}") ||
            LocalPage(JsonSerializer.SerializeToElement(new { phase = "idle", port })) != null)
            throw new InvalidOperationException("The local Sub-Store view accepted a foreign origin or inactive service.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            // Always exercise the idle-first case, even when the browser opens just one socket.
            using var idle = new TcpClient(AddressFamily.InterNetwork);
            await idle.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            await RenderAsync(state);
            if (frame.Child is not WebView2 view || loadError.IsOpen)
                throw new InvalidOperationException($"Sub-Store WebView2 could not start: {loadError.Message}");
            using var client = await AcceptRequestAsync(server, timeout.Token);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync(timeout.Token);
            if (request != $"GET /?api=http://127.0.0.1:{port} HTTP/1.1")
                throw new InvalidOperationException("Sub-Store did not use its own API origin.");
            var html = "<!doctype html><title>Sub-Store fixture</title><main>Local page</main>";
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n{html}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
            while (view.CoreWebView2.DocumentTitle != "Sub-Store fixture" && !loadError.IsOpen)
                await Task.Delay(50, timeout.Token);
            UpdateLayout();
            if (loadError.IsOpen || view.ActualHeight < 240 || view.ActualWidth < 320 ||
                !SameService(origin, view.CoreWebView2.Source))
                throw new InvalidOperationException($"Embedded Sub-Store did not fill the page: {loadError.Message}");
            ShowService(true);
            if (view.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Hidden Sub-Store continued displaying its browser.");
            // Reveal before the queued suspension runs, then exercise a longer hide.
            ShowService(false);
            await Task.Yield();
            ShowService(true);
            await Task.Delay(150, timeout.Token);
            ShowService(false);
            if (frame.Visibility != Visibility.Visible || frame.Child != view || service.Visibility != Visibility.Collapsed ||
                view.Visibility != Visibility.Visible || view.CoreWebView2.IsSuspended ||
                view.CoreWebView2.DocumentTitle != "Sub-Store fixture")
                throw new InvalidOperationException("Service details replaced the local page.");
        }
        finally
        {
            await RenderAsync(JsonSerializer.SerializeToElement(new { enabled = true, phase = "idle" }));
            if (frame.Child != null || service.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Stopping Sub-Store left a stale page.");
        }
    }
}
