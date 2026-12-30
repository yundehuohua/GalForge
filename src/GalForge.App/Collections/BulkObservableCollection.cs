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
    private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs Reset = new(NotifyCollectionChangedAction.Reset);

    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (ReferenceEquals(items, this)) return;
        CheckReentrancy();

        // Snapshot lazy queries before clearing: they may depend on the current contents.
        var source = items is T[] or List<T> ? items : items.ToArray();
        var target = (List<T>)Items;
        target.Clear();
        target.AddRange(source);
        NotifyReset();
    }

    protected override void ClearItems()
    {
        base.ClearItems();
        if (Items.Count == 0 && Items is List<T> { Capacity: >= 8192 } list)
            list.TrimExcess();
    }

    private void NotifyReset()
    {
        OnPropertyChanged(CountChanged);
        OnPropertyChanged(IndexerChanged);
        OnCollectionChanged(Reset);
    }

    public void PrependRangeCapped(IReadOnlyList<T> newestItems, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(newestItems);
        if (newestItems.Count == 0 || maxCount <= 0) return;

        CheckReentrancy();

        // Keep newest items first (matching prior Insert(0, item) ordering) up to maxCount.
        int takeNew = Math.Min(newestItems.Count, maxCount);
        int keepOld = Math.Min(Items.Count, maxCount - takeNew);

        var target = (List<T>)Items;
        var incoming = new T[takeNew];
        for (int i = 0; i < takeNew; i++)
            incoming[i] = newestItems[newestItems.Count - 1 - i];

        target.RemoveRange(keepOld, target.Count - keepOld);
        target.InsertRange(0, incoming);
        NotifyReset();
    }
}
