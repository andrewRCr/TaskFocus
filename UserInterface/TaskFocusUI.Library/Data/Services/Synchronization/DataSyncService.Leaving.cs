using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // saving what is waiting before signing out or closing
    public partial class DataSyncService
    {
        public Task<bool> SaveBeforeLeavingAsync(Func<Task<bool>> choose, bool required = false) =>
            SaveBeforeLeavingAsync(choose, required, null);

        internal async Task<bool> SaveBeforeLeavingAsync(Func<Task<bool>> choose, bool required, Task? deadline)
        {
            var session = _dataState.GetSession();
            session.FinalCollectionLoss = null;
            session.Leaving = true;
            var running = session.ActiveSync;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            var elapsed = deadline ?? Task.Delay(TimeSpan.FromSeconds(15), timeout.Token);
            var save = StartSync(session, () => SavePendingChanges(session, running, elapsed));
            bool accepted = false;
            try
            {
                if (await Task.WhenAny(save, elapsed) == save && await save)
                    return accepted = true;
                if (session.Token.IsCancellationRequested) return false;

                var choice = choose();
                if (await Task.WhenAny(choice, save).WaitAsync(session.Token) == save && await save)
                    return accepted = true;
                accepted = await choice.WaitAsync(session.Token) || required;
                if (accepted && save.IsCompleted && session.FailedCompletion is { Deleted: null } task)
                {
                    try { await PushTasks(session, task).WaitAsync(TimeSpan.FromSeconds(15), session.Token); }
                    catch (Exception ex) { LogError(ex.Message); }
                }
                return accepted;
            }
            catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                timeout.Cancel();
                // an accepted transition holds admission until its caller ends the session or closes
                if (!accepted)
                {
                    session.Leaving = false;
                    if (SaveImmediately) ScheduleSend(session, retry: true);
                }
            }
        }

        private async Task<bool> SavePendingChanges(ClientSession session, Task<bool>? running, Task deadline)
        {
            try
            {
                if (running != null) await running;
                session.Check();
                if (!HasPendingChanges(session)) return session.FinalCollectionLoss == null;

                _dataState.SetCurrentSyncStatus(ESyncStatus.SyncInProgress);
                DataSyncResult result = new();
                while (HasPendingChanges(session))
                {
                    try
                    {
                        result = _dataHelper.CombineSyncResults(result, await PushSync(session));
                        session.Check();
                    }
                    catch (Exception ex) when (!deadline.IsCompleted && !session.Token.IsCancellationRequested &&
                        session.FailedCompletion == null && ex is not HttpRequestException
                        { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                    {
                        var retry = Task.Delay(TimeSpan.FromSeconds(1), Clock, session.Token);
                        if (await Task.WhenAny(retry, deadline) == deadline || deadline.IsCompleted) throw;
                        await retry;
                    }
                }
                _dataState.SetLastSyncResult(result);
                _dataState.SetCurrentSyncStatus(ESyncStatus.Synchronized);
                return session.FinalCollectionLoss == null;
            }
            catch (Exception ex)
            {
                if (!session.Token.IsCancellationRequested)
                {
                    LogError(ex.Message);
                    if (SaveImmediately) session.RetryBlocked = BlocksRetry(ex);
                    _dataState.SetCurrentSyncStatus(ESyncStatus.SyncFailed);
                }
                return false;
            }
        }
    }
}
