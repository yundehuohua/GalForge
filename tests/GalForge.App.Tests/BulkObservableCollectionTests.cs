using System.Collections.ObjectModel;
using System.Collections.Specialized;
using GalForge.App.Collections;

namespace GalForge.App.Tests;

public sealed class BulkObservableCollectionTests
{
    [Fact]
    public void ReplacingWithAViewOfTheSameCollectionRetainsItsItems()
    {
        var items = new BulkObservableCollection<int> { 1, 2, 3, 4 };
        items.ReplaceAll(items.Where(i => i % 2 == 0));
        Assert.Equal(new[] { 2, 4 }, items);
        items.ReplaceAll(new ReadOnlyObservableCollection<int>(items));
        Assert.Equal(new[] { 2, 4 }, items);
    }

    [Fact]
    public void CappedInsertKeepsTheNewestRowsAndNotifiesOncePerBatch()
    {
        var items = new BulkObservableCollection<int> { 2, 1 };
        var notifications = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => notifications.Add(e.Action);
        items.PrependRangeCapped([3, 4], 3);
        Assert.Equal(new[] { 4, 3, 2 }, items);
        items.PrependRangeCapped([5, 6, 7, 8], 3);
        Assert.Equal(new[] { 8, 7, 6 }, items);
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, action => Assert.Equal(NotifyCollectionChangedAction.Reset, action));
    }
}
