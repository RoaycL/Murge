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
        var order = Array.IndexOf(original, _active);
        const string japan = "🇯🇵 Tokyo | long label for an international node on the compact layout 01";
        try
        {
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
            ConfigureLayout();
            Render();
        }
        await window.WaitForViewAsync(() => MemberList.ItemsPanelRoot is ItemsWrapGrid && SelectedMember == "DIRECT" &&
            _members.Count(b => b.IsLoaded && b.DataContext is "DIRECT" or "REJECT") == 2, "Could not restore cards.");
    }
}
