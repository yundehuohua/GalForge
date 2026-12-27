using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace GalForge.App.Collections;

/// <summary>
/// ObservableCollection with atomic bulk updates that emit a single Reset notification
/// instead of N individual Add/Remove notifications, avoiding UI layout storms on large archives.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();

        Items.Clear();
        if (items is IList<T> list)
        {
            for (int i = 0; i < list.Count; i++) Items.Add(list[i]);
        }
        else
        {
            foreach (var item in items) Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void PrependRangeCapped(IReadOnlyList<T> newestItems, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(newestItems);
        if (newestItems.Count == 0 || maxCount <= 0) return;

        CheckReentrancy();

        // Keep newest items first (matching prior Insert(0, item) ordering) up to maxCount.
        int takeNew = Math.Min(newestItems.Count, maxCount);
        int keepOld = Math.Min(Items.Count, maxCount - takeNew);

        var combined = new List<T>(takeNew + keepOld);
        for (int i = newestItems.Count - 1; i >= newestItems.Count - takeNew; i--)
        {
            combined.Add(newestItems[i]);
        }
        for (int i = 0; i < keepOld; i++)
        {
            combined.Add(Items[i]);
        }

        Items.Clear();
        for (int i = 0; i < combined.Count; i++) Items.Add(combined[i]);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
