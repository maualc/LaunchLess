using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace LauncherLess.Desktop.Infrastructure;

public sealed class ResettableObservableCollection<T> : ObservableCollection<T>
{
    public void Refresh()
    {
        CheckReentrancy();
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void ReplaceWith(IEnumerable<T> values)
    {
        var snapshot = values.ToArray();
        if (this.SequenceEqual(snapshot)) return;
        CheckReentrancy();
        Items.Clear();
        foreach (var value in snapshot) Items.Add(value);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
