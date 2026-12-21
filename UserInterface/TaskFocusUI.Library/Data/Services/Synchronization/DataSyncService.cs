using AutoMapper;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    public class DataSyncService : ServiceBase, IDataSyncService
    {
        private readonly IDataService _dataService;
        public event Action<CancellationToken, string>? CollectionEditLost;
        public string? FinalCollectionLoss => _dataState.GetSession().FinalCollectionLoss;
        private bool _hasLoadedSession;
        private readonly AsyncLocal<ClientSession?> _requestSession = new();
        private static readonly double[] RetrySeconds = [1, 4, 15, 30];

        public bool SaveImmediately { get; }

        public (bool Saving, bool Retrying) SaveSchedule
        {
            get
            {
                if (!SaveImmediately) return default;
                var session = _dataState.GetSession();
                return (session.ActiveSync != null || session.SendDelay != null, session.RetryScheduled);
            }
        }

        public TimeSpan? RequestHeaderTimeout
        {
            get
            {
                var session = _requestSession.Value;
                return session != null && session.ActiveSync != null && session == _dataState.GetSession()
                    && _dataState.GetLastSync() != DateTimeOffset.MinValue
                    ? TimeSpan.FromSeconds(session.Leaving ? 5 : 10) : null;
            }
        }

        internal TimeProvider Clock { get; init; } = TimeProvider.System;

        public DataSyncService(IMapper mapper,
                               IDataHelper dataHelper,
                               IDataState dataState,
                               IUserEndpoint userEndpoint,
                               ITaskEndpoint taskEndpoint,
                               IProjectEndpoint projectEndpoint,
                               IContextEndpoint contextEndpoint,
                               ILogger<DataSyncService> logger,                          
                               IDataService dataService, bool saveImmediately = false) : base(mapper, dataHelper, dataState, userEndpoint, taskEndpoint, projectEndpoint, contextEndpoint)
        {

            _mapper = mapper;
            _dataHelper = dataHelper;
            _dataState = dataState;
            _userEndpoint = userEndpoint;
            _taskEndpoint = taskEndpoint;
            _projectEndpoint = projectEndpoint;
            _contextEndpoint = contextEndpoint;

            SaveImmediately = saveImmediately;
            _logger = logger;
            _dataService = dataService;

            ((IDataStateInternal)_dataState).SaveSnapshotChanged += () => SaveSnapshotChanged?.Invoke();
            ((IDataStateInternal)_dataState).SaveRequested += session =>
            {
                if (SaveImmediately && session.ActiveSync == null) ScheduleSend(session, retry: false);
            };
            _dataService.SyncRequestHandler += DataService_SyncRequested;
            ((IDataStateInternal)_dataState).TaskEditLost += (token, notice) => CollectionEditLost?.Invoke(token, notice);
        }

        public event Action? SaveSnapshotChanged;

        public (CancellationToken Session, bool Pending, bool Writing) SaveSnapshot
        {
            get
            {
                var session = _dataState.GetSession();
                lock (session.Gate)
                    return (session.Token, session.SavePending, session.SaveWriting);
            }
        }

        // helper methods
        // ====================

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
            return !session.Token.IsCancellationRequested && !HasPendingChanges(session);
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

        private bool HasPendingChanges(ClientSession session)
        {
            lock (session.Gate)
                return _dataState.HasQueuedWrites();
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

        // synchronization logic
        // ====================

        // syncs at row level; LastUpdated determines who wins at the server
        private async Task Sync(ClientSession session)
        {
            if (_dataState.GetCurrentSyncStatus() == ESyncStatus.SyncInProgress) throw new Exception("Sync already in progress; operation aborted.");

            session.PushedUser = session.PushedSettings = false;
            var active = session.ActiveSync;
            bool PullInterrupted() => session.Leaving || session.ActiveSync != active;
            var previousUserPageValues = GetUserPageValues();
            _dataState.SetCurrentSyncStatus(ESyncStatus.SyncInProgress);
            LogInformation($"Starting synchronization... (LastSync prior: {_dataState.GetLastSync()})");

            // process any time-relevant changes to task state
            _dataService.PerformCompletedTaskCleanup();
            _dataService.PerformTodayTaskCleanup();

            // push all client rows locally changed since last sync to the server
            DataSyncResult pushResult = await PushSync(session);
            session.Check();
            // pull all records that have changed since last sync...
            // and update the local client data with any changes (inserts, deletions, updates)
            DataSyncResult pullResult = await PullSync(session, PullInterrupted);
            if (PullInterrupted())
            {
                _dataState.SetCurrentSyncStatus(ESyncStatus.Synchronized);
                return;
            }

            lock (session.Gate)
            {
                session.Check();
                session.RemoveDeletedRows(SavedRowExists);
            }
            _dataState.PublishSave(session);
            // then delete expired completed tasks, with the saved delay and the latest rows
            pushResult = _dataHelper.CombineSyncResults(pushResult, await _dataService.DeleteExpiredTasks());
            session.Check();

            var today = Clock.GetLocalNow().Date;
            // an acknowledged create can change grouping even when both copies already hold the new ID
            _dataService.UpdateAllWorkingDataAfterPull(pushResult.NumRowsInserted > 0 ||
                previousUserPageValues != GetUserPageValues() || PageRowsNeedRefresh(session, today));
            // clean up again with the settings this sync saved or pulled, so choosing "Immediately" or a shorter delay shows
            // at once (the next sync sends the changes)
            _dataService.PerformCompletedTaskCleanup();
            // the cursor can cross midnight after the page decision
            session.LastPageDecisionDate = today;
            _dataState.SetLastSync(Clock.GetLocalNow());

            LogInformation("Synchronization complete.");
            LogInformation($"PUSH: {pushResult.NumRowsInserted} rows inserted, {pushResult.NumRowsDeleted} rows deleted, {pushResult.NumRowsUpdated} rows updated.");
            LogInformation($"PULL: {pullResult.NumRowsInserted} rows inserted, {pullResult.NumRowsDeleted} rows deleted, {pullResult.NumRowsUpdated} rows updated.");
            _dataState.SetCurrentSyncStatus(ESyncStatus.Synchronized);
            _dataState.SetLastSyncResult(_dataHelper.CombineSyncResults(pushResult, pullResult));

        }

        private bool SavedRowExists(Type kind, int id)
        {
            if (kind == typeof(TaskDisplayModel)) return _dataState.GetTasks()!.Exists(row => row.Id == id);
            if (kind == typeof(ProjectDisplayModel)) return _dataState.GetProjects()!.Exists(row => row.Id == id);
            return _dataState.GetContexts()!.Exists(row => row.Id == id);
        }

        private (string? FirstName, string? LastName, bool CleanUpImmediately, int CleanUpDelayDays, int DeleteDelayDays) GetUserPageValues()
        {
            var user = _dataState.GetCurrentUser()!;
            var settings = _dataState.GetUserSettings()!;
            return (user.FirstName, user.LastName, settings.CleanUpImmediately, settings.CleanUpDelayDays, settings.DeleteDelayDays);
        }

        private bool PageRowsNeedRefresh(ClientSession session, DateTime today)
        {
            var previousDate = session.LastPageDecisionDate ?? _dataState.GetLastSync().Date;
            return !SyncRowComparison.KeepRows(_dataState.GetProjects()!, _dataState.GetWorkingProjects()!, SyncRowComparison.SameContent) ||
                   !SyncRowComparison.KeepRows(_dataState.GetContexts()!, _dataState.GetWorkingContexts()!, SyncRowComparison.SameContent) ||
                   (previousDate != today && _dataState.GetWorkingTasks()!.Any(task => task.DueDate is DateTime due &&
                       DuePresentation(due, previousDate) != DuePresentation(due, today)));
        }

        // the web uses overdue colour as well as the three relative labels shared with WPF
        private static (bool Overdue, bool Yesterday, bool Today, bool Tomorrow) DuePresentation(DateTime due, DateTime date) =>
            (due < date, due == date.AddDays(-1), due == date, due == date.AddDays(1));

        private async Task<DataSyncResult> PushSync(ClientSession session)
        {
            session.PushPass++;
            DataSyncResult result = new();
            if (_dataState.GetChangedUserData() is UserDisplayModel user)
                result = _dataHelper.CombineSyncResults(result, await PushSyncableUserData(session, user));
            session.Check();
            if (_dataState.GetChangedSettingsData() is UserSettingsDisplayModel settings)
                result = _dataHelper.CombineSyncResults(result, await PushSyncableUserData(session, settings));
            session.Check();

            var contexts = _dataState.GetChangedContextData();
            // tasks need the IDs of new parents to store their links
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, contexts, row => row.Clone(), creates: true));
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, _dataState.GetChangedProjectData(), row => row.Clone(), creates: true));
            HttpRequestException? skipped = null;
            result = _dataHelper.CombineSyncResults(result, await PushTasks(session, skipCreate: error =>
                skipped = skipped is { StatusCode: not HttpStatusCode.BadRequest } ? skipped : error));
            session.Check();
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, _dataState.GetChangedProjectData(), row => row.Clone()));
            session.Check();
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, contexts, row => row.Clone()));
            lock (session.Gate)
            {
                session.Check();
                if (contexts.Count == 0) _dataState.SetTempContextId(0);
            }
            // pulling now could show a stored task beside its unconfirmed draft
            if (skipped != null) throw skipped;
            if (SaveImmediately && (_dataHelper.SyncChangesDetected(result) || !HasPendingChanges(session))) session.RetryStep = 0;
            return result;
        }

        private async Task<DataSyncResult> PushRows<T>(ClientSession session, List<T> queue, Func<T, T> clone, bool creates = false)
            where T : class, ISyncableData
        {
            DataSyncResult result = new();
            T[] entries;
            lock (session.Gate) entries = queue.ToArray();
            foreach (var queued in entries)
                result = _dataHelper.CombineSyncResults(result, await PushRow(session, queue, queued, clone, creates));
            return result;
        }

        private async Task<DataSyncResult> PushRow<T>(ClientSession session, List<T> queue, T queued, Func<T, T> clone, bool creates)
            where T : class, ISyncableData
        {
            Guid? retryKey = null;
            while (true)
            {
                T sent;
                ClientSession.CreateAttempt? replay;
                object? create = null;
                ClientWrite? write = null;
                lock (session.Gate)
                {
                    session.Check();
                    if (!queue.Contains(queued)) return default;
                    replay = session.Creates.GetValueOrDefault(queued);
                    bool needsCreate = queued.Id == null && (!queued.Deleted.HasValue || replay != null);
                    if (creates != needsCreate || queued.Id.HasValue && queued.Deleted.HasValue && HasPendingTaskWrites(session))
                        return default;
                    // the reply can confirm only the body and snapshot from the earlier send
                    sent = replay?.Sent is T original ? original : clone(queued);
                    if (replay != null)
                        (create, write) = (replay.Body, replay.Write);
                    else if (needsCreate)
                    {
                        if (sent.ServerLastUpdated == DateTimeOffset.MinValue)
                            sent.ServerLastUpdated = DateTimeOffset.Now;
                        create = sent switch
                        {
                            ProjectDisplayModel project => _mapper.Map<ProjectModel>(project),
                            ContextDisplayModel context => _mapper.Map<ContextModel>(context),
                            _ => throw new InvalidOperationException()
                        };
                        write = session.Snapshot(queued, create, sent.ClientLastUpdated, sent.Deleted);
                        session.Creates[queued] = new(retryKey ?? Guid.NewGuid(), create, write, sent);
                    }
                }

                using var saving = new SaveWrite(_dataState, session);
                DataSyncResult pushed;
                long? revision;
                try { (pushed, revision) = await PushSyncableData(session, sent, queued, create, write, saving); }
                catch (HttpRequestException ex) when (retryKey == null && replay != null && ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    if (queued.Deleted.HasValue) return default;
                    retryKey = replay.Key;
                    continue;
                }
                lock (session.Gate)
                {
                    session.Check();
                    if (sent.Id.HasValue && sent.Deleted.HasValue && pushed.NumRowsDeleted == 0) return pushed;
                    if (IsSameRevision(queued, sent) && (revision == null || session.RevisionOf(queued) == revision))
                        queue.Remove(queued);
                    else
                        queued.ServerLastUpdated = sent.ServerLastUpdated;
                }
                return pushed;
            }
        }

        private bool HasPendingTaskWrites(ClientSession session)
        {
            lock (session.Gate) return _dataState.GetChangedTaskData().Exists(task => task.Id.HasValue);
        }

        private static bool IsSameRevision(ISyncableData queued, ISyncableData sent) =>
            queued.ClientLastUpdated == sent.ClientLastUpdated && queued.Deleted == sent.Deleted;

        private static bool IsSameRevision(ClientSession session, ISyncableData queued, ClientWrite write) =>
            session.RevisionOf(queued) == write.Revision && queued.ClientLastUpdated == write.MadeAt &&
            queued.Deleted == write.Deleted;

        private async Task<DataSyncResult> PushSyncableUserData(ClientSession session, ISyncableUserData userData)
        {
            DataSyncResult result = new();
            using var saving = new SaveWrite(_dataState, session);
            ISyncableUserData serverData = userData.DataType == ESyncableUserDataType.User ?
                await _userEndpoint.GetCurrentUserData() : await _userEndpoint.GetCurrentUserSettings();

            DateTimeOffset savedAt;
            object body;
            ClientWrite write;
            lock (session.Gate)
            {
                session.Check();
                if (QueuedChangeLoses(serverData, userData))
                {
                    if (userData.Id is { } id) session.Discard(userData, id);
                    Dequeue(userData);
                    return result;
                }

                savedAt = DateTimeOffset.Now;
                if (userData is UserDisplayModel user)
                {
                    var name = _mapper.Map<UserModel>(user);
                    name.ServerLastUpdated = savedAt;
                    body = name;
                }
                else
                {
                    var settings = _mapper.Map<UserSettingsModel>((UserSettingsDisplayModel)userData);
                    settings.ServerLastUpdated = savedAt;
                    body = settings;
                }
                write = session.Snapshot(userData, body, userData.ClientLastUpdated, null);
            }

            saving.Start();
            if (body is UserModel sentUser) await _userEndpoint.UpdateName(sentUser);
            else await _userEndpoint.UpdateUserSettings((UserSettingsModel)body);

            EDataRefreshType? refresh = null;
            lock (session.Gate)
            {
                session.Check();
                session.Acknowledge(write);
                bool current = session.RevisionOf(userData) == write.Revision && userData.ClientLastUpdated == write.MadeAt;
                if (body is UserModel sentName)
                {
                    var saved = _dataState.GetCurrentUser()!;
                    if (current)
                    {
                        saved = saved.Clone();
                        (saved.FirstName, saved.LastName) = (sentName.FirstName, sentName.LastName);
                        (saved.ClientLastUpdated, saved.ServerLastUpdated) = (sentName.ClientLastUpdated, savedAt);
                        if (ShowUser(saved, notify: false)) refresh = EDataRefreshType.User;
                    }
                    else
                    {
                        saved.ServerLastUpdated = savedAt;
                        if (_dataState.GetWorkingCurrentUser() is { } working) working.ServerLastUpdated = savedAt;
                    }
                    session.PushedUser = true;
                }
                else
                {
                    if (current)
                    {
                        var saved = _mapper.Map<UserSettingsDisplayModel>((UserSettingsModel)body);
                        if (ShowSettings(saved, notify: false)) refresh = EDataRefreshType.Settings;
                    }
                    else
                    {
                        _dataState.GetUserSettings()!.ServerLastUpdated = savedAt;
                        if (_dataState.GetWorkingUserSettings() is { } working) working.ServerLastUpdated = savedAt;
                    }
                    session.PushedSettings = true;
                }

                userData.ServerLastUpdated = savedAt;
                if (current) Dequeue(userData);
                result.NumRowsUpdated++;
            }

            if (refresh.HasValue && !session.Token.IsCancellationRequested)
                _dataState.InvokeDataStateChanged(refresh.Value.ToString());
            return result;
        }

        private void Dequeue(ISyncableUserData queued)
        {
            if (queued.DataType == ESyncableUserDataType.User) _dataState.SetChangedUserData(null);
            else _dataState.SetChangedSettingsData(null);
        }

        // a queued name or settings change loses only to a change saved elsewhere since this device last loaded or saved
        // the row, and then only if that change was made later. the first test needs no clock, so a device whose clock
        // differs from the server's still saves an edit made against the row it holds.
        private static bool QueuedChangeLoses(ISyncableUserData serverRow, ISyncableUserData queued) =>
            serverRow.ServerLastUpdated != queued.ServerLastUpdated && serverRow.ClientLastUpdated > queued.ClientLastUpdated;

        private bool ShowUser(UserDisplayModel user, bool notify = true)
        {
            _dataState.SetCurrentUser(user);
            if (_dataState.GetWorkingCurrentUser() is not UserDisplayModel workingUser) return false;
            if (_dataHelper.HasUserDataChanged(workingUser))
            {
                _dataState.SetWorkingCurrentUser(user.Clone(), notify);
                return true;
            }
            (workingUser.ServerLastUpdated, workingUser.ClientLastUpdated) = (user.ServerLastUpdated, user.ClientLastUpdated);
            return false;
        }

        // as ShowUser, for settings; cleanup reads these, so it follows the saved delays
        private bool ShowSettings(UserSettingsDisplayModel settings, bool notify = true)
        {
            _dataState.SetUserSettings(settings);
            if (_dataState.GetWorkingUserSettings() is not UserSettingsDisplayModel workingSettings) return false;
            if (_dataHelper.HasSettingsDataChanged(workingSettings))
            {
                _dataState.SetWorkingUserSettings(settings.Clone(), notify);
                return true;
            }
            (workingSettings.ServerLastUpdated, workingSettings.ClientLastUpdated) = (settings.ServerLastUpdated, settings.ClientLastUpdated);
            return false;
        }

        // process push at row level - task/project/context data
        private async Task<(DataSyncResult Result, long? Revision)> PushSyncableData(
            ClientSession session, ISyncableData data, ISyncableData queued, object? create, ClientWrite? write, SaveWrite saving)
        {
            DataSyncResult result = new();
            long? revision = write?.Revision;

            if (data.Id == null && data.Deleted.HasValue)
            {
                // was deleted locally before pushed to server; ignore
                return (result, revision);
            }

            if (data.Id == null) // doesn't exist on server; insert
            {
                saving.Start();
                switch (data.DataType)
                {
                    case ESyncableDataType.Project:
                        await PushNewProject(session, (ProjectDisplayModel)data, (ProjectDisplayModel)queued,
                            (ProjectModel)create!, write!);
                        break;
                    case ESyncableDataType.Context:
                        await PushNewContext(session, (ContextDisplayModel)data, (ContextDisplayModel)queued,
                            (ContextModel)create!, write!);
                        break;
                }

                result.NumRowsInserted++;
            }
            else if (data.Deleted.HasValue) // delete
            {
                switch (data.DataType)
                {
                    case ESyncableDataType.Project:

                        ProjectModel? serverProject = await _projectEndpoint.GetProjectById((int)data.Id);
                        session.Check();
                        if (HasPendingTaskWrites(session)) return (result, revision);
                        if (serverProject != null)
                        {
                            saving.Start();
                            await _projectEndpoint.DeleteProject(serverProject);
                        }
                        
                        break;

                    case ESyncableDataType.Context:

                        ContextModel? serverContext = await _contextEndpoint.GetContextById((int)data.Id);
                        session.Check();
                        if (HasPendingTaskWrites(session)) return (result, revision);
                        if (serverContext != null)
                        {
                            saving.Start();
                            await _contextEndpoint.DeleteContext(serverContext);
                        }

                        break;
                }
                        
                result.NumRowsDeleted++;
            }
            else // update
            {
                switch (data.DataType)
                {
                    case ESyncableDataType.Project:
                        (revision, result) = await PushCollection(session, (ProjectDisplayModel)data, (ProjectDisplayModel)queued,
                            _projectEndpoint.GetProjectById, _projectEndpoint.UpdateProject,
                            _dataState.GetChangedProjectData(), _dataState.GetProjects()!, _dataState.GetWorkingProjects()!,
                            (row, value) => row.ValueAssign(value), saving);
                        if (revision.HasValue) result.NumRowsUpdated++;
                        break;

                    case ESyncableDataType.Context:
                        (revision, result) = await PushCollection(session, (ContextDisplayModel)data, (ContextDisplayModel)queued,
                            _contextEndpoint.GetContextById, _contextEndpoint.UpdateContext,
                            _dataState.GetChangedContextData(), _dataState.GetContexts()!, _dataState.GetWorkingContexts()!,
                            (row, value) => row.ValueAssign(value), saving);
                        if (revision.HasValue) result.NumRowsUpdated++;
                        break;
                }
            }

            return (result, revision);
        }

        private async Task<(long? Revision, DataSyncResult Result)> PushCollection<T, TModel>(ClientSession session, T sent, T queued,
            Func<int, Task<TModel?>> lookup, Func<TModel, Task> put,
            List<T> queue, List<T> saved, List<T> working, Action<T, T> apply, SaveWrite saving)
            where T : class, ICollectionDisplayModel where TModel : class, ICollectionWriteModel
        {
            int id = sent.Id!.Value;
            var key = (typeof(T), id);
            DataSyncResult result = new();
            TModel? body;
            ClientWrite? dispatch = null;
            RenameStamp? rename;
            lock (session.Gate)
            {
                session.Check();
                if (session.RenameStamps.TryGetValue(key, out var pending)) pending.FirstPushPass ??= session.PushPass;
            }
            while ((body = await lookup(id)) != null)
            {
                int[] children;
                lock (session.Gate)
                {
                    session.Check();
                    if (queued.Deleted.HasValue || !queue.Contains(queued)) return (null, result);
                    rename = session.RenameStamps.GetValueOrDefault(key);
                    if (rename != null) rename.FirstPushPass ??= session.PushPass;
                    // a reader may have pulled since an earlier pass stamped the children
                    var due = rename != null && !Equals(body.Name, rename.Name.Value);
                    children = rename?.DueChildren(due, session.PushPass) ?? [];
                    if (children.Length == 0)
                    {
                        sent.ClientLastUpdated = queued.ClientLastUpdated;
                        dispatch = session.Snapshot(queued, body, sent.ClientLastUpdated, null);
                        body.Name = body.Name.Trim();
                        body.ClientLastUpdated = sent.ClientLastUpdated;
                        body.ServerLastUpdated = sent.ServerLastUpdated = DateTimeOffset.Now;
                        break;
                    }
                }
                foreach (var childId in children)
                {
                    TaskDisplayModel child;
                    lock (session.Gate)
                    {
                        session.Check();
                        if (queued.Deleted.HasValue || !queue.Contains(queued)) return (null, result);
                        if (!ReferenceEquals(rename, session.RenameStamps.GetValueOrDefault(key))) break;
                        var tasks = _dataState.GetChangedTaskData();
                        child = tasks.Find(row => row.Id == childId) ?? new TaskDisplayModel { Id = childId };
                        if (!tasks.Contains(child)) tasks.Add(child);
                    }
                    result = _dataHelper.CombineSyncResults(result, await PushTasks(session, child, rename));
                }
            }

            if (body != null)
            {
                saving.Start();
                try { await put(body); }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { body = null; }
            }

            var refresh = typeof(T) == typeof(ProjectDisplayModel) ? EDataRefreshType.Projects : EDataRefreshType.Contexts;
            if (body == null)
            {
                EndMissingCollection(session, id, queue, saved, working);
                _dataState.InvokeDataStateChanged(refresh.ToString());
                return (null, result);
            }

            bool changed = false;
            lock (session.Gate)
            {
                session.Check();
                session.Acknowledge(dispatch!);
                if (session.RenameStamps.TryGetValue(key, out var pending) && dispatch!.Fields!.Contains(pending.Name))
                    session.RenameStamps.Remove(key);
                if (!queued.Deleted.HasValue && saved.FindIndex(row => row.Id == id) is int index && index >= 0)
                {
                    var row = _mapper.Map<T>(body);
                    session.ApplyCollectionFields(typeof(T), id, row);
                    saved[index] = row;
                    if (working.Find(item => item.Id == id) is { } visible)
                    {
                        changed = visible.Name != row.Name || visible.OrderIndex != row.OrderIndex;
                        apply(visible, row);
                    }
                }
            }
            if (changed) _dataState.InvokeDataStateChanged(refresh.ToString());
            return (dispatch!.Revision, result);
        }

        private void EndMissingCollection<T>(ClientSession session, int id, List<T> queue, List<T> saved,
            List<T> working) where T : class, ICollectionDisplayModel
        {
            string? notice = null;
            lock (session.Gate)
            {
                session.Check();
                if (session.HasCollectionFields(typeof(T), id) && working.Find(row => row.Id == id) is { } row)
                {
                    var kind = row.DataType == ESyncableDataType.Project ? "project" : "context";
                    notice = $"Couldn’t save your edit to ‘{row.Name}’. This {kind} was deleted on another device.";
                    if (session.Leaving) session.FinalCollectionLoss = (session.FinalCollectionLoss + " " + notice).TrimStart();
                }
                session.EndRow(typeof(T), id);
                queue.RemoveAll(row => row.Id == id);
                saved.RemoveAll(row => row.Id == id);
                working.RemoveAll(row => row.Id == id);
            }
            _dataState.PublishSave(session);
            if (notice != null && !session.Token.IsCancellationRequested) CollectionEditLost?.Invoke(session.Token, notice);
        }

        private async Task<DataSyncResult> PushTasks(ClientSession session, TaskDisplayModel? only = null, RenameStamp? renewal = null,
            Action<HttpRequestException>? skipCreate = null)
        {
            DataSyncResult result = new();
            var queue = _dataState.GetChangedTaskData();
            TaskDisplayModel[] entries;
            lock (session.Gate) entries = only == null ? queue.ToArray() : [only];
            foreach (var queued in entries)
            {
                int? id;
                bool deleted;
                ClientSession.CreateAttempt? attempt;
                lock (session.Gate)
                {
                    session.Check();
                    if (!queue.Contains(queued)) continue;
                    attempt = session.Creates.GetValueOrDefault(queued);
                    (id, deleted) = (queued.Id, queued.Deleted.HasValue && attempt?.Body == null);
                    if (!deleted && id == null) session.Creating = queued;
                }

                using var saving = new SaveWrite(_dataState, session);
                if (deleted)
                {
                    if (id.HasValue)
                    {
                        saving.Start();
                        await _taskEndpoint.DeleteTask(new() { Id = id });
                    }
                    lock (session.Gate)
                    {
                        session.Check();
                        queue.Remove(queued);
                        session.Creates.Remove(queued);
                        if (id.HasValue) session.ForgetRenameChild(id.Value);
                    }
                    result.NumRowsDeleted++;
                    continue;
                }

                try
                {
                    // replay keeps the original body and snapshot so later edits stay pending
                    var body = (TaskModel?)attempt?.Body ??
                        (id is int savedId ? await _taskEndpoint.GetTaskById(savedId) : _mapper.Map<TaskModel>(queued));
                    if (body == null)
                    {
                        EndMissingTask(_dataState, session, id!.Value);
                        continue;
                    }
                    ClientWrite write;
                    bool waitingForProject, waitingForContext;
                    var basisInbox = body.InboxIndex;
                    RenameStamp[] stamps = [];
                    lock (session.Gate)
                    {
                        session.Check();
                        if (queued.Deleted.HasValue && attempt?.Body == null || !queue.Contains(queued)) continue;
                        var basis = _mapper.Map<TaskDisplayModel>(body);
                        write = attempt?.Body == null ? session.SnapshotTask(queued, body, basis) : attempt.Write;
                        (waitingForProject, waitingForContext) = UnsavedTaskParents(body);
                        if (id == null && attempt?.Body == null && (waitingForProject || waitingForContext)) continue;
                        if (id is int childId)
                        {
                            var linked = new List<RenameStamp>();
                            foreach (var stamp in session.RenameStamps.Values)
                            {
                                if (!stamp.Children.TryGetValue(childId, out var pass) ||
                                    pass != 0 && !ReferenceEquals(stamp, renewal)) continue;
                                if (stamp.Includes(basis.ProjectId, basis.ContextId) || stamp.Includes(body.ProjectId, body.ContextId))
                                    linked.Add(stamp);
                                else stamp.Children[childId] = session.PushPass;
                            }
                            stamps = linked.ToArray();
                            if (stamps.MaxBy(stamp => stamp.Name.Mutation) is { } latest &&
                                (write.Fields!.MaxBy(field => field.Mutation)?.Mutation ?? 0) < latest.Name.Mutation)
                                body.ClientLastUpdated = latest.Name.MadeAt;
                        }
                        if (id.HasValue && write.Fields is { Length: 0 } && stamps.Length == 0)
                        {
                            queue.Remove(queued);
                            _dataState.GetTasks()!.RemoveAll(row => row.Id == id);
                            _dataState.GetTasks()!.Add(_mapper.Map<TaskDisplayModel>(body));
                            continue;
                        }
                    }
                    if (id.HasValue)
                    {
                        try
                        {
                            if (!await PutTask(session, queued, body, basisInbox, stamps.Length > 0, saving)) continue;
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                        {
                            EndMissingTask(_dataState, session, id.Value);
                            continue;
                        }
                        result.NumRowsUpdated++;
                    }
                    else
                    {
                        if (await PostTask(session, queued, body, basisInbox, saving, write, attempt) is not { } created) continue;
                        body = created;
                        result.NumRowsInserted++;
                    }

                    bool sendCompletion = false;
                    lock (session.Gate)
                    {
                        session.Check();
                        if (id == null) write = session.Creates[queued].Write;
                        else if (waitingForProject || waitingForContext)
                            // keep the selection pending across the pull so parent confirmation can still find it
                            write = write with { Fields = write.Fields!.Where(field =>
                                !(waitingForProject && field.Field is nameof(body.ProjectId) or nameof(body.ProjectName) or nameof(body.ProjectIndex)) &&
                                !(waitingForContext && field.Field is nameof(body.ContextId) or nameof(body.ContextName) or nameof(body.ContextIndex))).ToArray() };
                        session.Acknowledge(write);
                        foreach (var stamp in stamps) stamp.Children[id!.Value] = session.PushPass;
                        if (id.HasValue && session.TaskRow(id.Value) is { } edited)
                        {
                            if (edited.Reopen?.FirstOrDefault(field => field.Field == nameof(TaskModel.Completed)) is { } reopen &&
                                write.Fields!.Contains(reopen))
                            {
                                edited.Reopen = null;
                                edited.ConfirmedReopen = sendCompletion = edited.Fields.GetValueOrDefault(nameof(TaskModel.Completed))?.Value is true;
                            }
                            if (body.Completed) edited.ConfirmedReopen = false;
                            if (!body.Completed) edited.DoneMayBeStored = false;
                            if (ReferenceEquals(session.FailedCompletion, queued)) session.FailedCompletion = null;
                        }
                        var confirmed = _mapper.Map<TaskDisplayModel>(body);
                        if (id == null)
                        {
                            var alias = queue.Find(row => row.Id.HasValue && row.Id == body.Id);
                            queued.Deleted ??= alias?.Deleted;
                            if (alias != null) queue.Remove(alias);
                            session.Handoff(queued, body.Id);
                            session.ForgetRenameChild(body.Id!.Value, body);
                            _dataState.GetTasks()!.RemoveAll(row => row.Id == null && row.TempLocalId == queued.TempLocalId);
                            queued.Id = body.Id;
                            session.Creates.Remove(queued);
                            if (queued.Deleted.HasValue) session.EndRow(typeof(TaskDisplayModel), body.Id!.Value);
                        }
                        var saved = _dataState.GetTasks()!;
                        saved.RemoveAll(row => row.Id == body.Id);
                        if (!queued.Deleted.HasValue) saved.Add(confirmed);
                        if (id == null) ((IDataServiceInternal)_dataService).PublishTaskCreate(queued, confirmed);
                        if (!queued.Deleted.HasValue && session.TaskRow(body.Id!.Value)?.Fields.Count is not > 0)
                            queue.Remove(queued);
                    }
                    if (SaveImmediately && id == null && !queued.Deleted.HasValue)
                        _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
                    saving.Stop();
                    if (sendCompletion || attempt?.Body != null) result = _dataHelper.CombineSyncResults(result, await PushTasks(session, queued));
                }
                catch (HttpRequestException ex) when (skipCreate != null && id == null && queued.Id == null &&
                    ex.StatusCode is not (null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                {
                    skipCreate(ex);
                }
                catch
                {
                    lock (session.Gate)
                        if (id is int failedId && session.TaskRow(failedId) is { ConfirmedReopen: true } task &&
                            task.Fields.GetValueOrDefault(nameof(TaskModel.Completed))?.Value is true) session.FailedCompletion = queued;
                    throw;
                }
                finally
                {
                    if (id == null) lock (session.Gate) session.Creating = null;
                }
            }
            return result;
        }

        private (bool Project, bool Context) UnsavedTaskParents(TaskModel body) =>
            (body.ProjectId == null && body.ProjectName != null &&
                _dataState.GetWorkingProjects()!.Any(p => p.Id == null && p.ProjectName == body.ProjectName),
             body.ContextId == null && body.ContextName != null &&
                _dataState.GetWorkingContexts()!.Any(c => c.Id == null && c.ContextName == body.ContextName));

        private async Task<bool> PutTask(ClientSession session, TaskDisplayModel queued, TaskModel body, int? basisInbox, bool stamping, SaveWrite saving)
        {
            while (true)
            {
                try
                {
                    Task request;
                    lock (session.Gate)
                    {
                        session.Check();
                        if (queued.Deleted.HasValue) return false;
                        request = _taskEndpoint.UpdateTask(body, preserveUnchangedName: stamping);
                    }
                    saving.Start();
                    await request;
                    return true;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    saving.Stop();
                    var project = await FindMissingTaskParent(session, body);
                    if (project == null) throw;
                    lock (session.Gate)
                    {
                        session.Check();
                        if (queued.Deleted.HasValue) return false;
                        RecoverTaskLink(session, body, project.Value, basisInbox);
                    }
                }
            }
        }

        private async Task<TaskModel?> PostTask(ClientSession session, TaskDisplayModel queued, TaskModel body, int? basisInbox,
            SaveWrite saving, ClientWrite write, ClientSession.CreateAttempt? attempt)
        {
            Guid key = attempt?.Key ?? Guid.NewGuid();
            bool refresh = false;
            while (true)
            {
                try
                {
                    Task<TaskModel> request;
                    lock (session.Gate)
                    {
                        session.Check();
                        if (queued.Deleted.HasValue && attempt?.Body == null) return null;
                        if (refresh)
                        {
                            body = _mapper.Map<TaskModel>(queued);
                            write = session.SnapshotTask(queued, body, _mapper.Map<TaskDisplayModel>(body));
                            if (UnsavedTaskParents(body) != (false, false))
                            {
                                // keep the key for the corrected send after the new parent has an ID
                                session.Creates[queued] = new(key, null, write);
                                return null;
                            }
                        }
                        session.Creates[queued] = new(key, body, write);
                        request = _taskEndpoint.AddTask(body, _dataState.GetCurrentUser()!.Id, key);
                    }
                    saving.Start();
                    return await ObserveCreateReply(session, queued, request, static row => row.Id);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    saving.Stop();
                    var missing = await FindMissingTaskParent(session, body, queued);
                    lock (session.Gate)
                    {
                        session.Check();
                        if (queued.Deleted.HasValue) return null;
                        refresh = attempt?.Body != null;
                        attempt = null;
                        if (missing is not bool project)
                        {
                            if (refresh) continue;
                            throw;
                        }
                        var (id, name, rank) = project
                            ? (nameof(body.ProjectId), nameof(body.ProjectName), nameof(body.ProjectIndex))
                            : (nameof(body.ContextId), nameof(body.ContextName), nameof(body.ContextIndex));
                        var attemptedId = project ? body.ProjectId : body.ContextId;
                        bool IsDraft(TaskDisplayModel row) => row.Id == null && row.TempLocalId == queued.TempLocalId;
                        var basis = _dataState.GetTasks()!.Find(IsDraft)!;
                        var working = _dataState.GetWorkingTasks()!.Find(IsDraft)!;
                        var fields = session.TaskRow(queued)?.Fields;
                        var currentId = fields?.TryGetValue(id, out var pending) == true ? pending.Value : queued[id];
                        bool stillSelected = Equals(currentId, attemptedId);
                        RecoverTaskLink(session, body, project, basisInbox, stillSelected);
                        session.Check();
                        if (queued.Deleted.HasValue) return null;
                        if (stillSelected || Equals(queued[id], attemptedId))
                            basis[id] = basis[name] = basis[rank] = queued[id] = queued[name] = queued[rank] = null!;
                        if (stillSelected && fields != null)
                            foreach (var field in new[] { id, name, rank }) fields.Remove(field);
                        if (stillSelected)
                        {
                            basis.InboxIndex = queued.InboxIndex ??= body.InboxIndex;
                            var corrected = working.Clone();
                            corrected[id] = corrected[name] = corrected[rank] = null!;
                            if (!corrected.CleanedUp && corrected.InboxIndex == null && queued.InboxIndex.HasValue)
                                fields?.Remove(nameof(body.InboxIndex));
                            if (!corrected.CleanedUp) corrected.InboxIndex ??= queued.InboxIndex;
                            ScalarChange.ClearChanges(corrected);
                            working.ValueAssign(corrected);
                            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
                        }
                        else if (working is { ProjectId: not null, ContextId: not null } && body.InboxIndex.HasValue)
                        {
                            // the replacement needs to clear the Inbox rank carried by the corrected POST
                            using var edit = session.Capture(typeof(TaskDisplayModel), queued, new ScalarChange(nameof(body.InboxIndex), body.InboxIndex, null));
                            session.Admit(edit, true);
                        }
                    }
                }
            }
        }

        private void RecoverTaskLink(ClientSession session, TaskModel body, bool project, int? basisInbox, bool reportLoss = true)
        {
            if (project) (body.ProjectId, body.ProjectName, body.ProjectIndex) = (null, null!, null);
            else (body.ContextId, body.ContextName, body.ContextIndex) = (null, null!, null);
            if (!body.CleanedUp && body.InboxIndex == null)
                body.InboxIndex = basisInbox ?? DataService.NextIndex(
                    _dataState.GetWorkingTasks()!.Concat(_dataState.GetTasks()!), row => row.InboxIndex);
            body.ServerLastUpdated = DateTimeOffset.Now;
            if (!reportLoss) return;
            var kind = project ? "project" : "context";
            var notice = $"Couldn’t save the {kind} assignment for ‘{body.TaskName}’. This {kind} was deleted on another device.";
            if (session.Leaving) session.FinalCollectionLoss = (session.FinalCollectionLoss + " " + notice).TrimStart();
            CollectionEditLost?.Invoke(session.Token, notice);
        }

        private async Task<bool?> FindMissingTaskParent(ClientSession session, TaskModel body, TaskDisplayModel? draft = null)
        {
            if (body.ProjectId is int project && await IsMissing(() => _projectEndpoint.GetProjectById(project))) return true;
            return body.ContextId is int context && await IsMissing(() => _contextEndpoint.GetContextById(context)) ? false : null;

            async Task<bool> IsMissing<T>(Func<Task<T>> read)
            {
                Task<T> request;
                lock (session.Gate)
                {
                    session.Check();
                    if (draft?.Deleted.HasValue == true) return false;
                    request = read();
                }
                var parent = await request;
                session.Check();
                return parent == null;
            }
        }

        internal static void EndMissingTask(IDataState state, ClientSession session, int id, bool notify = true)
        {
            string? notice = null;
            lock (session.Gate)
            {
                session.Check();
                var working = state.GetWorkingTasks();
                if (session.TaskRow(id)?.Fields.Count > 0 && working?.Find(row => row.Id == id) is { } row)
                {
                    notice = $"Couldn’t save your edit to ‘{row.TaskName}’. This task was deleted on another device.";
                    if (session.Leaving) session.FinalCollectionLoss = (session.FinalCollectionLoss + " " + notice).TrimStart();
                }
                session.EndRow(typeof(TaskDisplayModel), id);
                session.ForgetRenameChild(id);
                state.GetChangedTaskData().RemoveAll(row => row.Id == id);
                state.GetTasks()!.RemoveAll(row => row.Id == id);
                if (notify) working?.RemoveAll(row => row.Id == id);
            }
            if (notice != null && !session.Token.IsCancellationRequested) ((IDataStateInternal)state).TaskEditLost?.Invoke(session.Token, notice);
            if (notify) state.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
        }

        private static async Task<T> ObserveCreateReply<T>(
            ClientSession session, ISyncableData queued, Task<T> request, Func<T, int?> id)
        {
            try
            {
                var reply = await request;
                if (reply is null || id(reply) is not > 0)
                    throw new HttpRequestException("Create reply did not contain an ID.", null, HttpStatusCode.OK);
                return reply;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                lock (session.Gate) session.Creates.Remove(queued);
                throw;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or UnsupportedMediaTypeException)
            {
                throw new HttpRequestException("Could not read the create reply.", ex, HttpStatusCode.OK);
            }
        }

        private async Task PushNewProject(ClientSession session, ProjectDisplayModel sent, ProjectDisplayModel queued,
            ProjectModel body, ClientWrite write)
        {
            var acknowledged = await ObserveCreateReply(session, queued,
                _projectEndpoint.AddProject(body, _dataState.GetCurrentUser()!.Id, session.Creates[queued].Key), static row => row.Id);
            lock (session.Gate)
            {
                session.Check();
                var tempId = sent.TempLocalId;
                bool newer = !IsSameRevision(session, queued, write);
                session.Acknowledge(write);
                session.Handoff(queued, acknowledged.Id);
                if (tempId.HasValue)
                {
                    _dataState.GetProjects()!.RemoveAll(row => row.Id == acknowledged.Id);
                    _dataState.GetWorkingProjects()!.RemoveAll(row => row.Id == acknowledged.Id);
                    AcknowledgeNewProject(_dataState.GetProjects()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                    AcknowledgeNewProject(_dataState.GetWorkingProjects()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                }
                AcknowledgeNewProject(queued, acknowledged, newer);
                session.Creates.Remove(queued);
                if (!queued.Deleted.HasValue && _dataState.GetWorkingProjects()!.Find(row => row.Id == acknowledged.Id) is { } parent)
                    ((IDataServiceInternal)_dataService).ConfirmParentLink(session, parent);
                if (!newer) sent.ClientLastUpdated = queued.ClientLastUpdated;
                sent.ServerLastUpdated = acknowledged.ServerLastUpdated;
            }
            if (SaveImmediately && !queued.Deleted.HasValue) _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Projects));
        }

        private static void AcknowledgeNewProject(ProjectDisplayModel? row, ProjectModel acknowledged, bool keepRevision)
        {
            if (row == null) return;

            row.Id = acknowledged.Id;
            row.TempLocalId = null;
            row.UserId = acknowledged.UserId;
            row.ServerLastUpdated = acknowledged.ServerLastUpdated;
            if (!keepRevision)
            {
                row.ClientLastUpdated = acknowledged.ClientLastUpdated;
                row.DateCompleted = acknowledged.DateCompleted;
            }
        }

        private async Task PushNewContext(ClientSession session, ContextDisplayModel sent, ContextDisplayModel queued,
            ContextModel body, ClientWrite write)
        {
            var acknowledged = await ObserveCreateReply(session, queued,
                _contextEndpoint.AddContext(body, _dataState.GetCurrentUser()!.Id, session.Creates[queued].Key), static row => row.Id);
            lock (session.Gate)
            {
                session.Check();
                var tempId = sent.TempLocalId;
                bool newer = !IsSameRevision(session, queued, write);
                session.Acknowledge(write);
                session.Handoff(queued, acknowledged.Id);
                if (tempId.HasValue)
                {
                    _dataState.GetContexts()!.RemoveAll(row => row.Id == acknowledged.Id);
                    _dataState.GetWorkingContexts()!.RemoveAll(row => row.Id == acknowledged.Id);
                    AcknowledgeNewContext(_dataState.GetContexts()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                    AcknowledgeNewContext(_dataState.GetWorkingContexts()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                }
                AcknowledgeNewContext(queued, acknowledged, newer);
                session.Creates.Remove(queued);
                if (!queued.Deleted.HasValue && _dataState.GetWorkingContexts()!.Find(row => row.Id == acknowledged.Id) is { } parent)
                    ((IDataServiceInternal)_dataService).ConfirmParentLink(session, parent);
                if (!newer) sent.ClientLastUpdated = queued.ClientLastUpdated;
                sent.ServerLastUpdated = acknowledged.ServerLastUpdated;
                if (acknowledged.Id is int createdId) session.CreatedContextIds.Add(createdId);
            }
            if (SaveImmediately && !queued.Deleted.HasValue) _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Contexts));
        }

        private static void AcknowledgeNewContext(ContextDisplayModel? row, ContextModel acknowledged, bool keepRevision)
        {
            if (row == null) return;

            row.Id = acknowledged.Id;
            row.TempLocalId = null;
            row.UserId = acknowledged.UserId;
            row.ServerLastUpdated = acknowledged.ServerLastUpdated;
            if (!keepRevision) row.ClientLastUpdated = acknowledged.ClientLastUpdated;
        }

        // PULLSYNC(): gets all records that have changed since LastSync
        // updates local client data with any changes (inserts, deletions, updates)
        private async Task<DataSyncResult> PullSync(ClientSession session, Func<bool> interrupted)
        {
            DataSyncResult pullResult = new();

            // user data
            if (interrupted()) return pullResult;
            UserModel serverUser = await _userEndpoint.GetCurrentUserData();
            session.Check();
            if (serverUser.ServerLastUpdated >= _dataState.GetLastSync()) // remote changes have occurred
            {
                if (interrupted()) return pullResult;
                await PullSyncableUserData(session, serverUser);
                session.Check();
            }
            session.PushedUser = false; // no longer needed for reference

            // settings data
            if (interrupted()) return pullResult;
            UserSettingsModel serverSettings = await _userEndpoint.GetCurrentUserSettings();
            session.Check();
            if (serverSettings.ServerLastUpdated >= _dataState.GetLastSync()) // remote changes have occurred
            {
                if (interrupted()) return pullResult;
                await PullSyncableUserData(session, serverSettings);
                session.Check();
            }
            session.PushedSettings = false; // no longer needed for reference

            // task data
            if (interrupted()) return pullResult;
            var serverTasks = await _taskEndpoint.GetAllTasksForUser();
            lock (session.Gate)
            {
                session.Check();
                var saved = _dataState.GetTasks()!;
                var queue = _dataState.GetChangedTaskData();
                foreach (var row in saved.ToArray())
                    if (row.Id is int id && !serverTasks.Exists(task => task.Id == id))
                    {
                        EndMissingTask(_dataState, session, id);
                        pullResult.NumRowsDeleted++;
                    }

                var previous = saved.Where(row => row.Id.HasValue).ToDictionary(row => row.Id!.Value);
                saved.RemoveAll(row => !DataService.IsLiveTaskDraft(row, queue));
                var cursor = _dataState.GetLastSync();
                foreach (var row in _mapper.Map<List<TaskDisplayModel>>(serverTasks))
                {
                    if (queue.Exists(task => task.Id == row.Id && task.Deleted.HasValue)) continue;
                    saved.Add(row);
                    if (!previous.TryGetValue(row.Id!.Value, out var prior)) pullResult.NumRowsInserted++;
                    else if (row.ServerLastUpdated == cursor || (row.ServerLastUpdated > cursor && !SyncRowComparison.SameValues(prior, row)))
                        pullResult.NumRowsUpdated++;
                }
            }

            _dataState.PublishSave(session);

            // project data
            DataSyncResult projectsPullResult = new();
            bool projectsChanged = false;
            if (interrupted()) return pullResult;
            List<ProjectModel> serverProjects = await _projectEndpoint.GetAllProjectsForUser();
            session.Check();
            var changedRemoteProjectRows = serverProjects.Where(
                x => x.ServerLastUpdated >= _dataState.GetLastSync()).ToList();

            // handle local inserts/updates (originating from another client)
            foreach (var serverProject in changedRemoteProjectRows)
            {
                DataSyncResult serverProjectResult = PullSyncableData(session, _mapper.Map<ProjectDisplayModel>(serverProject), ref projectsChanged);
                projectsPullResult = _dataHelper.CombineSyncResults(projectsPullResult, serverProjectResult);
            }

            // handle local deletions (originating from another client)
            if (interrupted()) return pullResult;
            DataSyncResult projectDeletionResult = await PullServerDataDeletions(session, ESyncableDataType.Project);
            session.Check();
            projectsPullResult = _dataHelper.CombineSyncResults(projectsPullResult, projectDeletionResult);

            // cleanup temp push history

            if (projectsChanged || projectsPullResult.NumRowsDeleted > 0)
                _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Projects));
            if (_dataHelper.SyncChangesDetected(projectsPullResult))
                pullResult = _dataHelper.CombineSyncResults(pullResult, projectsPullResult);

            // context data
            DataSyncResult contextsPullResult = new();
            bool contextsChanged = false;
            if (interrupted()) return pullResult;
            List<ContextModel> serverContexts = await _contextEndpoint.GetAllContextsForUser();
            session.Check();
            // a retried create can carry a timestamp from before the current sign-in
            var changedRemoteContextRows = serverContexts.Where(
                x => x.ServerLastUpdated >= _dataState.GetLastSync() ||
                     (x.Id is int id && session.CreatedContextIds.Contains(id))).ToList();

            // handle local inserts/updates (originating from another client)
            foreach (var serverContext in changedRemoteContextRows)
            {
                DataSyncResult serverContextResult = PullSyncableData(session, _mapper.Map<ContextDisplayModel>(serverContext), ref contextsChanged);
                contextsPullResult = _dataHelper.CombineSyncResults(contextsPullResult, serverContextResult);
            }

            // handle local deletions (originating from another client)
            if (interrupted()) return pullResult;
            DataSyncResult contextDeletionResult = await PullServerDataDeletions(session, ESyncableDataType.Context);
            session.Check();
            contextsPullResult = _dataHelper.CombineSyncResults(contextsPullResult, contextDeletionResult);

            // cleanup temp push history
            session.CreatedContextIds.Clear();

            if (contextsChanged || contextsPullResult.NumRowsDeleted > 0)
                _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Contexts));
            if (_dataHelper.SyncChangesDetected(contextsPullResult))
                pullResult = _dataHelper.CombineSyncResults(pullResult, contextsPullResult);

            // finalize, return result
            if (!_dataHelper.SyncChangesDetected(pullResult)) LogInformation("No changes detected on pull.");
            LogInformation("Pull complete.");
            return pullResult;
        }

        // process local user data updates based on remote data row 
        private async Task<DataSyncResult> PullSyncableUserData(ClientSession session, ISyncableUserData userData)
        {
            DataSyncResult result = new();

            ISyncableUserData serverData = userData.DataType == ESyncableUserDataType.User ?
                await _userEndpoint.GetCurrentUserData() : await _userEndpoint.GetCurrentUserSettings();
                session.Check();

            if (serverData.ServerLastUpdated >= _dataState.GetLastSync())
            {
                // only pull if we didn't just push the change
                if (userData.DataType == ESyncableUserDataType.User && !session.PushedUser && _dataState.GetChangedUserData() == null ||
                    userData.DataType == ESyncableUserDataType.Settings && !session.PushedSettings && _dataState.GetChangedSettingsData() == null)
                {
                    // update local data store (with the row's own timestamps, which the next push compares)
                    switch (userData.DataType)
                    {
                        case ESyncableUserDataType.User:

                            UserModel serverUser = (UserModel)userData;
                            var displayServerUser = _mapper.Map<UserDisplayModel>(serverUser);
                            ShowUser(displayServerUser);

                            break;

                        case ESyncableUserDataType.Settings:

                            UserSettingsModel serverSettings = (UserSettingsModel)serverData;
                            var displayServerSettings = _mapper.Map<UserSettingsDisplayModel>(serverData); 
                            ShowSettings(displayServerSettings);

                            break;

                        default:
                            break;
                    }

                    result.NumRowsUpdated++;
                }
            }

            return result;
        }

        // process local task/project/context insert/update/deletes based on remote data row
        private DataSyncResult PullSyncableData(ClientSession session, ISyncableData data, ref bool changed)
        {
            DataSyncResult result = new();

            switch (data.DataType)
            {
                case ESyncableDataType.Project:
                    return PullCollection(session, (ProjectDisplayModel)data, _dataState.GetProjects()!,
                        _dataState.GetChangedProjectData(), SyncRowComparison.SameValues, SyncRowComparison.SameContent, ref changed);

                case ESyncableDataType.Context:
                    return PullCollection(session, (ContextDisplayModel)data, _dataState.GetContexts()!,
                        _dataState.GetChangedContextData(), SyncRowComparison.SameValues, SyncRowComparison.SameContent, ref changed);
                default:
                    break;
            }

            return result;
        }

        private DataSyncResult PullCollection<T>(ClientSession session, T row, List<T> saved, List<T> queue,
            Func<T, T, bool> same, Func<T, T, bool> sameContent, ref bool changed) where T : class, ISyncableData
        {
            lock (session.Gate)
            {
                session.Check();
                if (queue.Exists(edit => edit.Id == row.Id && edit.Deleted.HasValue)) return new();
                session.ApplyCollectionFields(typeof(T), row.Id!.Value, row);
                int index = saved.FindIndex(item => item.Id == row.Id);
                if (index < 0)
                {
                    saved.Add(row);
                    changed = true;
                    return new() { NumRowsInserted = 1 };
                }
                bool updated = !same(saved[index], row);
                changed |= !sameContent(saved[index], row);
                saved[index] = row;
                return new() { NumRowsUpdated = updated || row.ServerLastUpdated == _dataState.GetLastSync() ? 1 : 0 };
            }
        }

        private static bool IsLiveCreate(ISyncableData queued, int tempId) =>
            queued.Id == null && queued.TempLocalId == tempId && !queued.Deleted.HasValue;

        private void ShiftProjectsAfterRemoteDeletion(ProjectDisplayModel removed, List<ProjectDisplayModel> projects)
        {
            var shiftedCreates = projects.Where(project =>
                project.Id == null && project.TempLocalId.HasValue && project.OrderIndex > removed.OrderIndex).ToList();
            _dataService.ShiftCollectionOrderIndices(removed, projects);

            foreach (var project in shiftedCreates)
            {
                int tempId = project.TempLocalId!.Value;
                var queued = _dataState.GetChangedProjectData().Find(x => IsLiveCreate(x, tempId));
                if (queued == null) continue;

                queued.OrderIndex = project.OrderIndex;
                var working = _dataState.GetWorkingProjects()!.Find(x => x.Id == null && x.TempLocalId == tempId);
                if (working != null) working.OrderIndex = project.OrderIndex;
            }
        }

        // handles local deletions based on remote data type
        private async Task<DataSyncResult> PullServerDataDeletions(ClientSession session, ESyncableDataType dataType)
        {
            DataSyncResult pullDeletionsResult = new();

            switch (dataType)
            {
                case ESyncableDataType.Project:

                    List<ProjectModel> serverProjects = await _projectEndpoint.GetAllProjectsForUser();
                    session.Check();
                    var clientProjects = _dataState.GetProjects()!;

                    foreach (var clientDisplayProject in clientProjects.ToList())
                    {
                        bool keep = clientDisplayProject.Id == null
                            ? clientDisplayProject.TempLocalId is int tempId && _dataState.GetChangedProjectData().Exists(x => IsLiveCreate(x, tempId))
                            : serverProjects.Exists(x => x.Id == clientDisplayProject.Id);
                        if (!keep)
                        {
                            ShiftProjectsAfterRemoteDeletion(clientDisplayProject, clientProjects);
                            if (clientDisplayProject.Id is int id)
                                EndMissingCollection(session, id, _dataState.GetChangedProjectData(), clientProjects,
                                    _dataState.GetWorkingProjects()!);
                            else clientProjects.Remove(clientDisplayProject);
                            pullDeletionsResult.NumRowsDeleted++;
                        }
                    }

                    break;

                case ESyncableDataType.Context:

                    List<ContextModel> serverContexts = await _contextEndpoint.GetAllContextsForUser();
                    session.Check();

                    foreach (var clientDisplayContext in _dataState.GetContexts()!.ToList())
                    {
                        ContextModel? serverContext = serverContexts.Find(x => x.Id == clientDisplayContext.Id);
                        if (clientDisplayContext.Id.HasValue && serverContext == null) // not found on server? delete locally
                        {
                            // ensure other contexts have updated OrderIndex values
                            _dataService.ShiftCollectionOrderIndices(clientDisplayContext, _dataState.GetContexts()!);
                            EndMissingCollection(session, clientDisplayContext.Id.Value, _dataState.GetChangedContextData(),
                                _dataState.GetContexts()!, _dataState.GetWorkingContexts()!);
                            pullDeletionsResult.NumRowsDeleted++;
                        }
                    }
                    break;

                default:
                    break;
            }

            return pullDeletionsResult;
        }
    }
}
