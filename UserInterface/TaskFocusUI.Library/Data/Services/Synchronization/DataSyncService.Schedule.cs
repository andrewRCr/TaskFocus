using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // when to send, when to sync, and when to try again
    public partial class DataSyncService
    {
        private async void DataService_SyncRequested(object? sender, string source)
        {
            if (SaveImmediately && source is nameof(DataService.AddProject) or nameof(DataService.AddContext)) return;
            var session = _dataState.GetSession();
            var success = await TrySync();
            if (session.Token.IsCancellationRequested) return;
            if (success) LogInformation($"{GetTopLevelString(source)}'s requested sync operation has been handled.");
            else LogError($"{GetTopLevelString(source)}'s requested sync operation failed.");
        }

        public Task<bool> TrySync(Action<Exception>? onFailure = null)
        {
            var session = _dataState.GetSession();
            if (session.Leaving) return Task.FromResult(false);
            if (session.ActiveSync is { } running) return SyncAfter(session, running, onFailure);
            return StartSync(session, () => TrySyncCore(session, onFailure));
        }

        private async Task<bool> SyncAfter(ClientSession session, Task<bool> running, Action<Exception>? onFailure)
        {
            if (!SaveImmediately)
            {
                try { await Task.Delay(1000, session.Token); }
                catch (OperationCanceledException) { return false; }
            }
            if (session.Leaving) return false;

            await running;
            return !session.Token.IsCancellationRequested && !session.Leaving && await TrySync(onFailure);
        }

        private Task<bool> StartSync(ClientSession session, Func<Task<bool>> run, bool drain = false)
        {
            var completion = new TaskCompletionSource<bool>();
            session.ActiveSync = completion.Task;
            var revision = session.WriteRevision;
            if (SaveImmediately)
            {
                session.RetryBlocked = false;
                CancelSendDelay(session);
                SaveSnapshotChanged?.Invoke();
            }
            _ = CompleteSync();
            return completion.Task;

            async Task CompleteSync()
            {
                bool saved;
                if (SaveImmediately) _requestSession.Value = session;
                try { saved = await run(); }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                    return;
                }
                finally
                {
                    if (session.ActiveSync == completion.Task)
                    {
                        session.ActiveSync = null;
                        if (SaveImmediately && session.Leaving) SaveSnapshotChanged?.Invoke();
                        else if (SaveImmediately) ScheduleSend(session, retry: drain || session.WriteRevision == revision);
                    }
                }
                completion.SetResult(saved);
            }
        }

        private static void CancelSendDelay(ClientSession session)
        {
            var delay = session.SendDelay;
            session.SendDelay = null;
            session.RetryScheduled = false;
            delay?.Cancel();
        }

        private void ScheduleSend(ClientSession session, bool retry)
        {
            if (session.Token.IsCancellationRequested || session.Leaving || session.ActiveSync != null) return;
            bool pending = HasPendingChanges(session);
            if (pending && !retry && session.SendDelay != null && !session.RetryScheduled) return;
            CancelSendDelay(session);
            if (pending && (!retry || !session.RetryBlocked) && _dataState.GetLastSync() != DateTimeOffset.MinValue)
            {
                session.RetryScheduled = retry;
                var seconds = retry ? RetrySeconds[session.RetryStep] : .25;
                if (retry && session.RetryStep < RetrySeconds.Length - 1) session.RetryStep++;
                var delay = session.SendDelay = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                _ = SendAfterDelay(session, delay, seconds);
            }
            SaveSnapshotChanged?.Invoke();
        }

        private async Task SendAfterDelay(ClientSession session, CancellationTokenSource delay, double seconds)
        {
            using (delay)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(seconds), Clock, delay.Token); }
                catch (OperationCanceledException) { return; }
                if (session.SendDelay != delay) return;
                session.SendDelay = null;
                session.RetryScheduled = false;
                if (session == _dataState.GetSession() && !session.Token.IsCancellationRequested && !session.Leaving &&
                    session.ActiveSync == null && HasPendingChanges(session))
                    await StartSync(session, () => SendPending(session), drain: true);
            }
        }

        private async Task<bool> SendPending(ClientSession session)
        {
            while (!session.Token.IsCancellationRequested && !session.Leaving && HasPendingChanges(session))
            {
                var revision = session.WriteRevision;
                try
                {
                    var result = await PushSync(session);
                    if (!_dataHelper.SyncChangesDetected(result) && revision == session.WriteRevision) break;
                }
                catch (Exception ex)
                {
                    if (session.Token.IsCancellationRequested) return false;
                    LogError(ex.Message);
                    if (!session.Leaving && revision != session.WriteRevision) continue;
                    session.RetryBlocked = BlocksRetry(ex);
                    return false;
                }
            }
            if (session.Token.IsCancellationRequested || HasPendingChanges(session)) return false;
            // another device moved a task this just saved: the page, and maybe the new parent, are fetched now and not at the next timed sync
            return !session.FoundMovedTask || session.Leaving || await TrySyncCore(session, null);
        }

        private static bool BlocksRetry(Exception ex) => ex is HttpRequestException
        {
            StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound or HttpStatusCode.Conflict
        };

        private async Task<bool> TrySyncCore(ClientSession session, Action<Exception>? onFailure)
        {
            bool initial = _dataState.GetLastSync() == DateTimeOffset.MinValue;
            if (initial && _hasLoadedSession) StartTimer(session);

            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (initial) await InitSync(session);
                    else await Sync(session);
                    return !session.Token.IsCancellationRequested;
                }
                catch (Exception ex)
                {
                    if (session.Token.IsCancellationRequested || session.Leaving) return false;
                    LogError($"Sync retry attempt {i + 1}: Exception : {ex.Message}");
                    if (!initial || i == 2)
                    {
                        if (SaveImmediately) session.RetryBlocked = BlocksRetry(ex);
                        _dataState.SetCurrentSyncStatus(ESyncStatus.SyncFailed);
                        onFailure?.Invoke(ex);
                        return false;
                    }
                    try { await Task.Delay(1000, session.Token); }
                    catch (OperationCanceledException) { return false; }
                    if (session.Leaving) return false;
                }
            }
            return false;
        }

        private bool HasPendingChanges(ClientSession session)
        {
            lock (session.Gate)
                return _dataState.HasQueuedWrites();
        }

        private async Task InitSync(ClientSession session)
        {
            var loadDate = Clock.GetLocalNow().Date;
            await _dataService.FetchAllRemoteData();
            session.Check();
            _dataService.PerformCompletedTaskCleanup();
            _dataService.PerformTodayTaskCleanup();
            session.LastPageDecisionDate = loadDate;
            _dataState.SetLastSync(Clock.GetLocalNow());
            _dataState.SetLastSyncResult(new DataSyncResult());
            _dataState.SetCurrentSyncStatus(ESyncStatus.Synchronized);
            _hasLoadedSession = true;
            StartTimer(session);
        }

        private void StartTimer(ClientSession session)
        {
            if (session.HasTimer || session.Token.IsCancellationRequested) return;
            session.HasTimer = true;
            _ = PeriodicSync(session);
        }

        private async Task PeriodicSync(ClientSession session)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_dataState.GetSyncIntervalSeconds()), Clock);
            try
            {
                while (await timer.WaitForNextTickAsync(session.Token))
                {
                    if (session.Token.IsCancellationRequested) return;
                    await TrySync();
                }
            }
            catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
        }
    }
}
