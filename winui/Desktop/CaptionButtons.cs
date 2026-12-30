using System.Runtime.InteropServices;

namespace Client;

public sealed partial class MainWindow
{
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_NCMOUSELEAVE = 0x02A2;

    private delegate bool EnumWindowsProc(nint window, nint data);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint data);

    // Closing to the tray hides the window while the pointer is still over the
    // close caption button. Windows never sends the matching leave message, so
    // the button kept its hover highlight the next time the window appeared
    // (microsoft-ui-xaml#12232). Post the leave messages ourselves; a real pointer
    // move over a caption button restores the highlight immediately.
    private void ResetCaptionButtons()
    {
        if (!_customTitle || _closed) return;
        var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (window == 0) return;
        PostMessageW(window, WM_NCMOUSELEAVE, 0, 0);
        PostMessageW(window, WM_MOUSELEAVE, 0, 0);
        // The caption buttons' input sink is a child window of the frame.
        EnumChildWindows(window, static (child, _) =>
        {
            PostMessageW(child, WM_NCMOUSELEAVE, 0, 0);
            PostMessageW(child, WM_MOUSELEAVE, 0, 0);
            return true;
        }, 0);
    }
}
