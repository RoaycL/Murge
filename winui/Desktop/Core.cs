using System.Runtime.InteropServices;

namespace Client;

internal sealed record Overview(string Version, string Mode, int MixedPort, int ControllerPort,
    bool Tun, int Connections, long Upload, long Download, long Memory, int HttpPort = -1, int SocksPort = -1);

internal sealed record ConnectionRow(string Id, string Host, string Address, string Process,
    string Network, string Rule, string Chain, long Upload, long Download, string Start, string ProcessPath = "", string[]? Hops = null,
    string RuleType = "", string RulePayload = "");
internal sealed record ConnectionSnapshot(ConnectionRow[] Rows, long Upload, long Download);
internal sealed record PolicyContext(string Id, ulong Revision);
internal sealed record PolicySnapshot(PolicyGroup[] Groups, Dictionary<string, long[]> History, PolicyContext Profile);

public sealed record RuleRow(int Index, string Type, string Payload, string Proxy, long? Hits, bool Disabled = false, string? LastHit = null)
{
    internal int? ActiveCount { get; set; }
    internal long ActiveBytes { get; set; }
    internal bool Ambiguous { get; set; }
    public string Usage => $"{Hits?.ToString("N0") ?? "—"} · {ActiveCount?.ToString("N0") ?? "—"}";
    public string UsageTip => Views.RuleUsage.Describe(this);
}
public sealed record PolicyGroup(string Name, string Type, string Current, string[] Members, string Icon = "", string Fixed = "")
{
    internal bool CanPin => Type is "URLTest" or "Fallback";
    internal bool CanChoose => Type == "Selector" || CanPin;
    internal string Confirmed => CanPin ? Fixed : Current;
    internal string Highlight => Confirmed.Length > 0 ? Confirmed : Current;
}

internal sealed class CoreException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static class Core
{
    [DllImport("desktop_core", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern IntPtr desktop_call_v1(byte[] input, nuint length);

    [DllImport("desktop_core", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern void desktop_free_v1(IntPtr result);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Listener(IntPtr text);

    [DllImport("desktop_core", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern void desktop_listen_v1(Listener listener);

    private static Listener? _listener;
    public static bool IsStandalone { get; private set; }

    public static async Task<JsonElement> StartAsync(MainWindow window)
    {
        var queue = window.DispatcherQueue;
        _listener = pointer =>
        {
            var message = Marshal.PtrToStringUTF8(pointer);
            if (message != null) queue.TryEnqueue(() => window.Receive(message));
        };
        desktop_listen_v1(_listener);
        var result = await RunAsync<JsonElement>(new { op = "start" }, default);
        IsStandalone = true;
        return result;
    }

    public static int Installer() => Call<int>(new { op = "installer" });
    public static Task<JsonElement> InvokeAsync(string channel, object?[] args) =>
        RunAsync<JsonElement>(new { op = "invoke", channel, payload = args }, default);
    public static Task<ConnectionRow[]> ClosedConnectionsAsync(CancellationToken token) =>
        RunAsync<ConnectionRow[]>(new { op = "invoke", channel = "winui:closed", payload = Array.Empty<object>() }, token);

    internal static string AppData() => Call<string>(new { op = "appData" });
    public static string ProductName() => Call<string>(new { op = "brand" });
    public static Task<Overview> OverviewAsync(CancellationToken token) =>
        RunAsync<Overview>(new { op = "overview" }, token);
    public static Task<ConnectionSnapshot> ConnectionSnapshotAsync(CancellationToken token) =>
        RunAsync<ConnectionSnapshot>(new { op = "connectionSnapshot" }, token);

    public static Task<ConnectionRow[]> ConnectionsAsync(CancellationToken token) =>
        RunAsync<ConnectionRow[]>(new { op = "connections" }, token);
    public static Task<RuleRow[]> RulesAsync(CancellationToken token) =>
        RunAsync<RuleRow[]>(new { op = "rules" }, token);
    public static Task<PolicyGroup[]> PoliciesAsync(CancellationToken token) =>
        RunAsync<PolicyGroup[]>(new { op = "policies" }, token);
    internal static Task<PolicySnapshot> PolicySnapshotAsync(CancellationToken token) =>
        RunAsync<PolicySnapshot>(new { op = "policySnapshot" }, token);
    public static Task CloseAsync(string id, CancellationToken token) =>
        RunAsync<bool>(new { op = "close", id }, token);
    public static Task SelectAsync(string group, string member, CancellationToken token, PolicyContext? profile = null) =>
        RunAsync<bool>(new { op = "select", group, member, profile }, token);
    public static Task<PolicyGroup> PinAsync(string group, string member, CancellationToken token, PolicyContext? profile = null) =>
        RunAsync<PolicyGroup>(new { op = "pin", group, member, profile }, token);

    // Native requests use finite controller timeouts. Never block the UI or
    // deliver a late result to a page that the user has already left.
    private static Task<T> RunAsync<T>(object request, CancellationToken token) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            T result = Call<T>(request);
            token.ThrowIfCancellationRequested();
            return result;
        }, token);

    private static T Call<T>(object request)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        if (bytes.Length > 32 * 1024 * 1024) throw new ArgumentException(L("请求内容超过 32 MiB，请缩小配置后重试。"));
        IntPtr ptr = desktop_call_v1(bytes, (nuint)bytes.Length);
        if (ptr == IntPtr.Zero) throw new InvalidOperationException(L("原生组件未能处理请求。"));
        try
        {
            using var response = JsonDocument.Parse(Marshal.PtrToStringUTF8(ptr)!);
            var root = response.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                var code = error.GetProperty("code").GetString()!;
                var message = code switch
                {
                    "UPSTREAM_UNREACHABLE" => L("无法连接本地内核，请在概览检查内核状态。"),
                    "UPSTREAM_TIMEOUT" => L("等待内核响应超时，请稍后刷新。"),
                    "UNAUTHORIZED" => L("控制器认证失败，请在内核设置中检查控制器。"),
                    _ => error.GetProperty("message").GetString()! switch
                    {
                        "更新包尚未就绪，请重新检查更新。" => L("更新包尚未就绪，请重新检查更新。"),
                        "可安装的版本已变更，请重新确认。" => L("可安装的版本已变更，请重新确认。"),
                        "安装更新时请提供有效的版本号。" => L("安装更新时请提供有效的版本号。"),
                        "应用正在退出，请稍后重试" => L("应用正在退出，请稍后重试"),
                        var detail => detail
                    }
                };
                throw new CoreException(code, message);
            }
            return root.GetProperty("data").Deserialize<T>(Json)
                ?? throw new JsonException(L("内核未返回数据。"));
        }
        finally
        {
            desktop_free_v1(ptr);
        }
    }
}

internal static class Format
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "—";
        double amount = bytes;
        int unit = 0;
        while (amount >= 1024 && unit < Units.Length - 1)
        {
            amount /= 1024;
            unit++;
        }
        return $"{amount:0.##} {Units[unit]}";
    }
}
