using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using TaskFocusDesktop.Utilities;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace TaskFocusDesktop.Tests;

internal static class WpfThread
{
    private static readonly Lazy<Task<Dispatcher>> Ready = new(Start);
    private static TimeoutException? _dispatcherTimeout;
    internal static DialogHost ShellHost { get; private set; } = null!;

    internal static async Task Run(Func<Task> test)
    {
        if (_dispatcherTimeout != null) throw _dispatcherTimeout;

        var cancellation = TestContext.Current.CancellationToken;
        try
        {
            var dispatcher = await Ready.Value.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            var operation = dispatcher.InvokeAsync(test, DispatcherPriority.Normal, cancellation);
            await operation.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(45), cancellation);
        }
        catch (TimeoutException error)
        {
            _dispatcherTimeout = new TimeoutException("A WPF test exceeded its time limit on the shared STA dispatcher.", error);
            throw _dispatcherTimeout;
        }
    }

    private static Task<Dispatcher> Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                PlatformProvider.Current = new XamlPlatformProvider();

                // the controls need these resources even when their item templates are never displayed
                var resources = app.Resources;
                resources["TaskItem_Template"] = new DataTemplate();
                resources["NavigationListBoxStyle"] = new Style(typeof(ListBox));
                resources["NavigationListBoxItemStyle"] = new Style(typeof(ListBoxItem));
                resources["HeaderTextStyle"] = new Style(typeof(TextBlock));
                resources["addNewCollectionIconButtonTemplate"] = new Style(typeof(Button));
                resources["IsSelectedCollectionToColorConverter"] = new IsSelectedCollectionToColorConverter();
                resources["ForegroundMainBrush"] = Brushes.Black;
                resources["ForegroundHighlightBrush"] = Brushes.Blue;
                resources["ForegroundHighlightSecondaryBrush"] = Brushes.Blue;
                resources["BackgroundLightestGreyBrush"] = Brushes.LightGray;
                // register the host that the delete view model looks up after submitting
                ShellHost = new DialogHost { Identifier = "ShellDialogHost" };
                ShellHost.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                ready.SetResult(dispatcher);
                Dispatcher.Run();
            }
            catch (Exception error)
            {
                if (!ready.TrySetException(error)) throw;
            }
        }) { IsBackground = true, Name = "TaskFocus WPF tests" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
