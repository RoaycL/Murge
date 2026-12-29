using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Client.Views;

// Match by lifetime, so a restarted controller cannot retarget an open drawer.
internal sealed class ConnectionRows : ObservableCollection<ConnectionItem>
{
    internal void Apply(ConnectionRow[] rows, int sort, bool history, bool canClose)
    {
        var ordered = sort switch
        {
            1 => rows.OrderByDescending(ConnectionsPage.StartedAt).ToArray(),
            2 => rows.OrderByDescending(r => (ulong)r.Download + (ulong)r.Upload).ToArray(),
            3 => rows.OrderBy(r => r.Process, StringComparer.OrdinalIgnoreCase).ToArray(),
            4 => rows.OrderBy(r => r.Host, StringComparer.OrdinalIgnoreCase).ToArray(),
            _ => rows
        };
        // In the steady state there is no need to index or rebuild the list.
        int same = 0;
        while (same < Count && same < ordered.Length && this[same].Key == (ordered[same].Id, ordered[same].Start))
            same++;
        if (same == Count && same == ordered.Length)
        {
            for (int i = 0; i < Count; i++) this[i].Update(ordered[i]);
            return;
        }
        var next = new List<ConnectionItem>(rows.Length);
        if (sort == 0 && !history)
        {
            // Default live order keeps surviving rows in place, then appends arrivals.
            var remaining = rows.ToDictionary(row => (row.Id, row.Start));
            foreach (var item in this)
            {
                if (!remaining.Remove(item.Key, out var row)) continue;
                item.Update(row);
                next.Add(item);
            }
            foreach (var row in remaining.Values)
                next.Add(new ConnectionItem(row, false) { CanClose = canClose });
        }
        else
        {
            var existing = this.ToDictionary(item => item.Key);
            foreach (var row in ordered)
            {
                if (existing.TryGetValue((row.Id, row.Start), out var item)) item.Update(row);
                else item = new ConnectionItem(row, history) { CanClose = canClose };
                next.Add(item);
            }
        }
        // Preserve the scroll anchor for a single arrival/departure. For bulk churn
        // send one reset instead of moving the same suffix thousands of times.
        int first = 0;
        while (first < Count && first < next.Count && this[first] == next[first]) first++;
        if (first == Count && first == next.Count) return;
        if (Math.Abs(next.Count - Count) == 1)
        {
            int tail = Math.Min(Count, next.Count) - first;
            while (tail > 0 && this[Count - tail] == next[next.Count - tail]) tail--;
            if (tail == 0)
            {
                if (next.Count > Count) Insert(first, next[first]);
                else RemoveAt(first);
                return;
            }
        }
        CheckReentrancy();
        Items.Clear();
        foreach (var item in next) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
