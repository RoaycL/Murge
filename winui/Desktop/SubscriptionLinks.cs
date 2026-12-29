using Microsoft.Win32;
using System.Runtime.InteropServices;
using Client.Views;

namespace Client;

internal static class SubscriptionLinks
{
    private const string Key = @"Software\Classes\murge";
    private const string Open = @"shell\open\command";
    private const string Owner = "MurgeSubscriptionHandler";
    private static string Command => $"\"{Environment.ProcessPath}\" {SubscriptionLink.Flag} \"%1\"";
    private enum Status { Available, Owned, Other }

    private static Status ReadStatus()
    {
        using var registered = Registry.CurrentUser.OpenSubKey(Key);
        if (registered == null)
        {
            using var other = Registry.ClassesRoot.OpenSubKey("murge");
            return other == null ? Status.Available : Status.Other;
        }
        using var command = registered.OpenSubKey(Open);
        return registered.GetValue(Owner) is 1 && registered.GetValue("URL Protocol") is string &&
            string.Equals(command?.GetValue("") as string, Command, StringComparison.OrdinalIgnoreCase)
            ? Status.Owned : Status.Other;
    }

    internal static bool Enabled => ReadStatus() == Status.Owned;

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SHChangeNotify(uint change, uint flags, IntPtr item1, IntPtr item2);

    internal static async Task EditAsync()
    {
        var status = ReadStatus();
        var title = L("网页订阅导入");
        var conflict = L("murge:// 已由其他应用或安装位置注册，已保留原关联。");
        if (status == Status.Other) { await Notice(title, conflict); return; }
        bool enable = status == Status.Available;
        var description = enable
            ? L("允许当前 Windows 用户从网页打开 murge://install-config 链接。每次下载前都会确认来源，导入后不自动启用。")
            : L("已允许网页订阅导入。关闭后将移除当前用户的 murge:// 关联，不影响已导入的订阅。");
        if (!await Dialog(title, ScrollContent(Label(description)), enable ? L("启用") : L("停用")).ShowAsync()) return;
        if (ReadStatus() != status) { await Notice(title, conflict); return; }
        if (enable)
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            if (key.ValueCount != 0 || key.SubKeyCount != 0) { await Notice(title, conflict); return; }
            try
            {
                key.SetValue("", "URL:Murge");
                key.SetValue(Owner, 1, RegistryValueKind.DWord);
                using var open = key.CreateSubKey(Open);
                open.SetValue("", Command);
                key.SetValue("URL Protocol", "");
                SingleInstance.ListenForLinks();
            }
            catch
            {
                Registry.CurrentUser.DeleteSubKeyTree(Key, false);
                throw;
            }
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(Key, false);
            SingleInstance.StopLinks();
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
    }

    private static readonly Queue<string> Pending = new();
    private static bool showing;

    // Called on the UI dispatcher after the core and locale are ready. Do not
    // interrupt an open editor or open two confirmation dialogs at once.
    internal static bool Enqueue(string link)
    {
        if (Pending.Count >= 3) return false;
        Pending.Enqueue(link);
        if (!showing) _ = DrainAsync();
        return true;
    }

    private static async Task DrainAsync()
    {
        showing = true;
        try
        {
            while (Pending.TryDequeue(out var raw))
            {
                Ui.Window.Receive("reveal");
                while (Ui.Window.ActiveDialog is { } dialog)
                {
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Unloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
                    {
                        dialog.Unloaded -= Unloaded;
                        closed.TrySetResult();
                    }
                    dialog.Unloaded += Unloaded;
                    await closed.Task;
                }
                if (!Enabled || SubscriptionLink.Parse(raw) is not { } link)
                {
                    await Notice(L("网页订阅导入"), L("链接无效或网页订阅导入未启用，未发起下载。"));
                    continue;
                }
                await ProfilesPage.ConfirmWebImportAsync(link);
            }
        }
        catch (Exception)
        {
            // Never send URI/parser details or the link to the log or UI.
            Pending.Clear();
            Ui.Window.Report(new InvalidOperationException(L("无法处理订阅链接，请在配置页手动导入。")), L("网页订阅导入"));
        }
        finally { showing = false; }
    }
}
