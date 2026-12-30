using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Client.Views;

public sealed partial class PoliciesPage
{
    internal async Task CheckMembersAsync(MainWindow window, Func<Task> capture)
    {
        if (!Smoke.Enabled || _active == null) throw new InvalidOperationException();
        var original = _groups;
        var history = _history;
        var layout = _layout;
        var preferences = _preferences;
        var order = Array.IndexOf(original, _active);
        const string japan = "🇯🇵 Tokyo | long label for an international node on the compact layout 01";
        try
        {
            _preferences = new();
            _groups = [.. original];
            _groups[order] = _active with { Members = ["REJECT", "DIRECT", japan, "US"] };
            _history = new() { ["REJECT"] = [14, 0], [japan] = [100, 0, 19], ["DIRECT"] = [90] };
            _layout = layout with { Sort = NodeSort.Latency };
            Render();
            if (!MemberList.Items.Cast<string>().SequenceEqual([japan, "DIRECT", "REJECT", "US"]) ||
                !HistoryDetail("REJECT", "").Contains("50%") || SelectedMember != "DIRECT")
                throw new InvalidOperationException("Delay order, history or selected member changed.");
            MainWindow.InvokeSmokeButton(MemberLayout);
            Border? Row() => _members.FirstOrDefault(b => b.IsLoaded && b.DataContext as string == japan);
            await window.WaitForViewAsync(() => MemberList.ItemsPanelRoot is ItemsStackPanel &&
                Row()?.FindName("CountryFlag") is Image { Source: SvgImageSource, ActualWidth: > 0 },
                "Local country artwork did not load in the row layout.");
            var tile = Row()!;
            var title = (TextBlock)tile.FindName("NodeName");
            var flag = (Image)tile.FindName("CountryFlag");
            if (title.IsTextTrimmed || title.TextWrapping != TextWrapping.Wrap || title.Text != japan[5..] ||
                title.ActualHeight <= title.FontSize * 1.5 || SelectedMember != "DIRECT" ||
                title.TransformToVisual(tile).TransformPoint(new(title.ActualWidth, title.ActualHeight)).X > tile.ActualWidth + 1 ||
                SortCaption.IsTextTrimmed || AvailableOnly.ActualWidth <= 0 || MemberLayout.ActualWidth <= 0)
                throw new InvalidOperationException("List layout clipped controls, truncated the node name or lost selection.");
            var bitmap = new RenderTargetBitmap();
            for (int attempt = 0; ; attempt++)
            {
                await bitmap.RenderAsync(flag);
                var buffer = await bitmap.GetPixelsAsync();
                using var reader = DataReader.FromBuffer(buffer);
                var pixels = new byte[buffer.Length];
                reader.ReadBytes(pixels);
                if (Enumerable.Range(0, pixels.Length / 4).Any(i => pixels[4 * i + 3] != 0 && pixels[4 * i + 2] > pixels[4 * i + 1]))
                    break;
                if (attempt >= 30) throw new InvalidOperationException("The Japanese flag rendered without red pixels.");
                await Task.Delay(30);
            }
            await capture();
            AvailableOnly.IsChecked = true;
            MemberSearch.Text = "tokyo";
            Render();
            var requests = new List<string>();
            await SmokeProbeAsync(name => { requests.Add(name); return Task.FromResult(0L); });
            if (!requests.SequenceEqual([japan]) || MemberList.Items.Count != 0 || MemberTools.IsEnabled)
                throw new InvalidOperationException("The filtered test probed hidden nodes or kept a failed node visible.");
        }
        finally
        {
            AvailableOnly.IsChecked = false;
            MemberSearch.Text = "";
            _groups = original;
            _history = history;
            _layout = layout;
            _preferences = preferences;
            ConfigureLayout();
            Render();
        }
        await CheckProfileIsolationAsync();
        await window.WaitForViewAsync(() => MemberList.ItemsPanelRoot is ItemsWrapGrid && SelectedMember == "DIRECT" &&
            _members.Count(b => b.IsLoaded && b.DataContext is "DIRECT" or "REJECT") == 2, "Could not restore cards.");
    }

    private async Task CheckProfileIsolationAsync()
    {
        // Two subscriptions expose identical group and node names. A tray change
        // while a test is in flight must invalidate both its delay and selection.
        var original = new PolicySnapshot(_groups, _history, _context);
        var preferences = _preferences;
        var first = original with { Profile = new("first", 1) };
        var other = new PolicySnapshot(_groups, new() { ["DIRECT"] = [44] }, new("second", 2));
        var late = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _preferences = new();
            ApplySnapshot(first);
            var name = _active!.Name;
            _preferences.Pins[ProfileId] = [name];
            _layout = new(true, NodeSort.Name);
            SaveLayout();
            _preferences = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(_preferences))!;
            _pending = "REJECT"; // A click that the core has not confirmed yet.
            Render();
            await SmokeProbeAsync(_ => Task.FromResult(91L), "DIRECT");
            var probe = SmokeProbeAsync(_ => late.Task, "REJECT");
            if (_pending != "REJECT" || SelectedMember != "REJECT" || !_testing.Contains("REJECT") || Delay("DIRECT") != 91)
                throw new InvalidOperationException("Could not stage a pending selection and probe.");
            ApplySnapshot(other);
            late.SetResult(12);
            await probe.WaitAsync(TimeSpan.FromSeconds(5));
            if (SelectedMember != "DIRECT" || _pending != null || Pinned(name) || _layout != new Layout() ||
                _manual.Count != 0 || _delays.Count != 0 || Delay("DIRECT") != 44 || !MemberTools.IsEnabled)
                throw new InvalidOperationException("A profile switch leaked a pin, view, selection or probe.");
            ApplySnapshot(first with { Profile = new("first", 3) });
            if (!Pinned(name) || !_layout.Rows || _layout.Sort != NodeSort.Name || _manual.Count != 0)
                throw new InvalidOperationException("The first profile did not recover its own layout.");
        }
        finally
        {
            late.TrySetResult(0);
            _preferences = preferences;
            ApplySnapshot(original);
        }
    }
}
