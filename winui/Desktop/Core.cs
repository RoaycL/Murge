using System.Runtime.InteropServices;
using System.Text.Json;

namespace Client;

internal sealed record Overview(string Version, string Mode, int MixedPort, int ControllerPort,
    bool Tun, int Connections, long Upload, long Download, long Memory);

internal sealed record ConnectionRow(string Id, string Host, string Address, string Process,
    string Network, string Rule, string Chain, long Upload, long Download, string Start);

public sealed record RuleRow(int Index, string Type, string Payload, string Proxy, long? Hits);
public sealed record PolicyGroup(string Name, string Type, string Current, string[] Members);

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

    public static string ProductName() => Call<string>(new { op = "brand" });
    public static Task<Overview> OverviewAsync(CancellationToken token) =>
        RunAsync<Overview>(new { op = "overview" }, token);
    public static Task<ConnectionRow[]> ConnectionsAsync(CancellationToken token) =>
        RunAsync<ConnectionRow[]>(new { op = "connections" }, token);
    public static Task<RuleRow[]> RulesAsync(CancellationToken token) =>
        RunAsync<RuleRow[]>(new { op = "rules" }, token);
    public static Task<PolicyGroup[]> PoliciesAsync(CancellationToken token) =>
        RunAsync<PolicyGroup[]>(new { op = "policies" }, token);
    public static Task CloseAsync(string id, CancellationToken token) =>
        RunAsync<bool>(new { op = "close", id }, token);
    public static Task SelectAsync(string group, string member, CancellationToken token) =>
        RunAsync<bool>(new { op = "select", group, member }, token);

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
        IntPtr ptr = desktop_call_v1(bytes, (nuint)bytes.Length);
        if (ptr == IntPtr.Zero) throw new InvalidOperationException("原生组件未能处理请求。");
        try
        {
            using var response = JsonDocument.Parse(Marshal.PtrToStringUTF8(ptr)!);
            var root = response.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                var code = error.GetProperty("code").GetString()!;
                var message = code switch
                {
                    "UPSTREAM_UNREACHABLE" => "无法连接本地内核，请确认桌面版已启动内核。",
                    "UPSTREAM_TIMEOUT" => "等待内核响应超时，请稍后刷新。",
                    "UNAUTHORIZED" => "控制器认证失败，请在桌面版检查内核设置。",
                    _ => error.GetProperty("message").GetString()!
                };
                throw new CoreException(code, message);
            }
            return root.GetProperty("data").Deserialize<T>(Json)
                ?? throw new JsonException("内核未返回数据。");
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
