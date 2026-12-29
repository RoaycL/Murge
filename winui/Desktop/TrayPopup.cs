using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Client;

public sealed partial class MainWindow
{
    private TrayPopup? trayPopup;
    private int trayRequest;

    private async Task EnableTrayAsync()
    {
        try { await Call("winui:tray-ready"); }
        catch (Exception error) { Report(error, L("托盘已切换到系统菜单")); }
    }

    private async Task OpenTrayAsync(string position)
    {
        int request = ++trayRequest;
        try
        {
            var model = await Call("winui:tray-model");
            if (_closed || request != trayRequest || !model.Bool("open")) return;
            if (position.Split(',') is not [var left, var top] ||
                !int.TryParse(left, out int x) || !int.TryParse(top, out int y))
                throw new InvalidOperationException(L("无法确定托盘位置。"));
            trayPopup ??= new TrayPopup(OnTrayError);
            trayPopup.Toggle(new PointInt32(x, y), model);
        }
        catch (Exception error)
        {
            if (_closed || request != trayRequest) return;
            trayPopup?.Dismiss();
            try { await Call("winui:tray-fallback"); }
            catch (Exception fallback) { OnTrayError(fallback); return; }
            Report(error, L("托盘已切换到系统菜单"));
        }
    }

    private void OnTrayError(Exception error)
    {
        if (_closed) return;
        trayPopup?.Dismiss();
        Reveal();
        Report(error, L("托盘操作失败"));
    }

    // This window is independent of Surface. A right click must work while the
    // main window is hidden, without revealing it or navigating past an editor.
    private sealed partial class TrayPopup : Microsoft.UI.Xaml.Window
    {
        private readonly Action<Exception> report;
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private PointInt32 anchor;
        private RectInt32 work;
        private double scale;
        private int generation;
        private long? hiddenAt;
        private bool disposing;
        private bool changing;
        internal TrayPanel Menu { get; }

        internal TrayPopup(Action<Exception> report, Action<string>? onCommand = null)
        {
            this.report = report;
            try
            {
                AppWindow.IsShownInSwitchers = false;
                var presenter = OverlappedPresenter.Create();
                presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
                AppWindow.SetPresenter(presenter);
                Menu = new TrayPanel(onCommand ?? Dispatch, Dismiss, ResizeMenu);
                Content = Menu;
                Activated += (_, e) =>
                {
                    if (e.WindowActivationState == WindowActivationState.Deactivated) Dismiss();
                };
                AppWindow.Closing += (_, e) =>
                {
                    if (disposing) return;
                    e.Cancel = true;
                    Dismiss();
                };
                timer.Tick += async (_, _) => await RefreshMenuAsync();
            }
            catch { DisposeWindow(); throw; }
        }

        internal void DisposeWindow()
        {
            disposing = true;
            ++generation;
            timer.Stop();
            Close();
        }

        internal void Dismiss()
        {
            if (disposing || !AppWindow.IsVisible) return;
            ++generation;
            hiddenAt = Environment.TickCount64;
            timer.Stop();
            AppWindow.Hide();
        }

        internal void Toggle(PointInt32 point, JsonElement model)
        {
            if (AppWindow.IsVisible) { Dismiss(); return; }
            // Explorer takes focus just before sending a second right click.
            if (hiddenAt is long last && Environment.TickCount64 - last < 300) return;
            ++generation;
            anchor = point;
            work = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest).WorkArea;
            // Move the hidden HWND first, so per-monitor DPI comes from the
            // taskbar that was clicked, even across negative desktop coordinates.
            AppWindow.MoveAndResize(new RectInt32(work.X, work.Y, 100, 100));
            var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
            scale = dpi == 0 ? 1 : dpi / 96d;
            bool glass = !Smoke.Enabled && Ui.Window.BlurBehindDrawers;
            try
            {
                if (!glass) SystemBackdrop = null;
                else if (SystemBackdrop == null && DesktopAcrylicController.IsSupported())
                    SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            catch (System.Runtime.InteropServices.COMException) { SystemBackdrop = null; }
            Menu.HasBackdrop = SystemBackdrop != null;
            Menu.Language = Locale.LanguageTag;
            Menu.UpdateModel(model, true);
            Activate();
            if (!Smoke.Enabled && !changing && AppWindow.IsVisible) timer.Start();
        }

        internal static RectInt32 Place(PointInt32 point, RectInt32 area, double scale, double height,
            int frameWidth = 0, int frameHeight = 0, double panelWidth = TrayPanel.PanelWidth)
        {
            int margin = (int)Math.Round(8 * scale);
            int FitSize(double dips, int frame, int available) =>
                Math.Clamp((int)Math.Round(dips * scale) + frame, 1, Math.Max(1, available - margin * 2));
            int width = FitSize(panelWidth, frameWidth, area.Width);
            int h = FitSize(Math.Clamp(height, 30, TrayPanel.PanelMaxHeight), frameHeight, area.Height);
            int Fit(int origin, int length, int cursor, int size)
            {
                int low = origin + margin;
                // Pick a side from the click position alone so shorter submenus
                // keep the same edge anchored to a top or side taskbar.
                int start = cursor < origin + length / 2 ? cursor : cursor - size;
                return Math.Clamp(start, low, Math.Max(low, origin + length - margin - size));
            }
            return new RectInt32(Fit(area.X, area.Width, point.X, width), Fit(area.Y, area.Height, point.Y, h), width, h);
        }

        private void ResizeMenu(double height)
        {
            // Even a borderless presenter can retain a non-client frame. Size
            // the XAML content in DIPs, but fit the entire HWND in the work area.
            var outer = AppWindow.Size;
            var client = AppWindow.ClientSize;
            var rect = Place(anchor, work, scale, height,
                Math.Max(0, outer.Width - client.Width), Math.Max(0, outer.Height - client.Height), Menu.PreferredWidth);
            if (AppWindow.Position.X != rect.X || AppWindow.Position.Y != rect.Y ||
                outer.Width != rect.Width || outer.Height != rect.Height)
                AppWindow.MoveAndResize(rect);
        }

        private async Task RefreshMenuAsync()
        {
            timer.Stop();
            int current = generation;
            try
            {
                var model = await Call("winui:tray-model");
                if (current != generation || changing || !AppWindow.IsVisible) return;
                Menu.UpdateModel(model, false);
                timer.Start();
            }
            catch (Exception error) { if (current == generation) report(error); }
        }

        private async void Dispatch(string id)
        {
            bool keepOpen = id.StartsWith("module:", StringComparison.Ordinal);
            if (keepOpen && changing) return;
            if (!keepOpen) Dismiss();
            else
            {
                ++generation;
                timer.Stop();
                changing = true;
            }
            try { await Call("winui:tray-activate", id); }
            catch (Exception error) { if (!disposing) report(error); }
            finally
            {
                if (keepOpen && !disposing)
                {
                    changing = false;
                    if (AppWindow.IsVisible) await RefreshMenuAsync();
                }
            }
        }
    }
}
