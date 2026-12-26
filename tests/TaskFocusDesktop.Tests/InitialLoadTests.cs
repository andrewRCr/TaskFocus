using Caliburn.Micro;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class InitialLoadTests
{
    [Fact]
    public Task TheInboxFillsWhenTheFirstLoadRecoversOnItsTimer() => WpfThread.Run(async () =>
    {
        var clock = new SessionAccountRequestTests.SessionClock(useRealTimers: false);
        using var f = new SessionFixture(clock);
        var inbox = new InboxViewModel(new EventAggregator(), new AppState { AppWindowHeight = 800 },
            null!, f.State, f.Data, f.Helper);
        await inbox.HandleAsync(new ViewSwitchedEvent(ViewCatalog.ContentPanel.MainContent, ViewCatalog.MainContentView.Inbox), default);

        try
        {
            f.Api.RejectTaskLists = true;
            Assert.False(await f.SignIn("first"));
            Assert.Null(inbox.InboxTasks);

            var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.State.DataStateChanged += (kind, _) =>
            {
                if (kind == nameof(EDataRefreshType.SyncStatus) && f.Data.GetCurrentSyncStatus() == ESyncStatus.Synchronized)
                    synced.TrySetResult();
            };
            f.Api.RejectTaskLists = false;
            clock.Advance(TimeSpan.FromSeconds(180));

            Assert.Single(clock.Timers);
            await synced.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "first task 1", "first task 2" }, inbox.InboxTasks!.Select(task => task.TaskName));
        }
        finally
        {
            inbox.StopWatchingTaskData();
            f.Data.ResetDataStateOnLogout();
        }
    });
}
