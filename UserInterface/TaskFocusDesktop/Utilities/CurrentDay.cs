using System;
using System.ComponentModel;
using System.Windows.Threading;

namespace TaskFocusDesktop.Utilities;

// the day that words such as "Today" and their colours are told from. the rows bind to it, so a new day changes those two and nothing else
public sealed class CurrentDay : INotifyPropertyChanged
{
    public static CurrentDay Instance { get; } = new();

    internal Func<DateTime> Clock { get; set; } = () => DateTime.Today;
    public DateTime Date { get; private set; } = DateTime.Today;
    public event PropertyChangedEventHandler? PropertyChanged;

    // a look each minute also finds a midnight the computer slept through
    internal static DispatcherTimer Watch() =>
        new(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => Instance.Look(), Dispatcher.CurrentDispatcher);

    internal void Look()
    {
        var today = Clock();
        if (today == Date) return;
        Date = today;
        PropertyChanged?.Invoke(this, new(nameof(Date)));
    }
}
