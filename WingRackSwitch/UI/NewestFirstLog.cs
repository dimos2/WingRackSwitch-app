using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace WingRackSwitch.UI;

/// <summary>
/// Monitor rows, newest first, at most <see cref="Capacity"/>. A batch goes in with one change
/// notification instead of one shift and one notification per message.
/// </summary>
public sealed class NewestFirstLog<T> : ObservableCollection<T>
{
    public NewestFirstLog(int capacity) => Capacity = capacity;

    public int Capacity { get; }

    /// <summary>Adds messages given oldest first; the oldest rows past the capacity drop off.</summary>
    public void AddBatch(IReadOnlyList<T> oldestFirst)
    {
        if (oldestFirst.Count == 0) return;
        if (oldestFirst.Count == 1)
        {
            // One message: the usual notification keeps selection and scroll exactly as before.
            Insert(0, oldestFirst[0]);
            if (Count > Capacity) RemoveAt(Count - 1);
            return;
        }
        CheckReentrancy();
        var list = (List<T>)Items;
        int take = Math.Min(oldestFirst.Count, Capacity);
        var newestFirst = new T[take];
        for (int i = 0; i < take; i++) newestFirst[i] = oldestFirst[oldestFirst.Count - 1 - i];
        list.InsertRange(0, newestFirst);
        if (list.Count > Capacity) list.RemoveRange(Capacity, list.Count - Capacity);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
