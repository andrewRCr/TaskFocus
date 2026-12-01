using AutoMapper;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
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
        private bool _hasLoadedSession;

        internal TimeProvider Clock { get; init; } = TimeProvider.System;

        public DataSyncService(IMapper mapper,
                               IDataHelper dataHelper,
                               IDataState dataState,
                               IUserEndpoint userEndpoint,
                               ITaskEndpoint taskEndpoint,
                               IProjectEndpoint projectEndpoint,
                               IContextEndpoint contextEndpoint,
                               ILogger<DataSyncService> logger,                          
                               IDataService dataService) : base(mapper, dataHelper, dataState, userEndpoint, taskEndpoint, projectEndpoint, contextEndpoint)
        {

            _mapper = mapper;
            _dataHelper = dataHelper;
            _dataState = dataState;
            _userEndpoint = userEndpoint;
            _taskEndpoint = taskEndpoint;
            _projectEndpoint = projectEndpoint;
            _contextEndpoint = contextEndpoint;

            _logger = logger;
            _dataService = dataService;

            _dataService.SyncRequestHandler += DataService_SyncRequested;
        }

        // helper methods
        // ====================

        private async void DataService_SyncRequested(object? sender, string source)
        {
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
            try { await Task.Delay(1000, session.Token); }
            catch (OperationCanceledException) { return false; }
            if (session.Leaving) return false;

            await running;
            return !session.Token.IsCancellationRequested && !session.Leaving && await TrySync(onFailure);
        }

        private static Task<bool> StartSync(ClientSession session, Func<Task<bool>> run)
        {
            var completion = new TaskCompletionSource<bool>();
            session.ActiveSync = completion.Task;
            _ = CompleteSync();
            return completion.Task;

            async Task CompleteSync()
            {
                bool saved;
                try { saved = await run(); }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                    return;
                }
                finally
                {
                    if (session.ActiveSync == completion.Task) session.ActiveSync = null;
                }
                completion.SetResult(saved);
            }
        }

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
                    if (i == 2)
                    {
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
            session.Leaving = true;
            var running = session.ActiveSync;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            var elapsed = deadline ?? Task.Delay(TimeSpan.FromSeconds(15), timeout.Token);
            var save = StartSync(session, () => SavePendingChanges(session, running));
            bool accepted = false;
            try
            {
                if (await Task.WhenAny(save, elapsed) == save && await save)
                    return accepted = true;
                if (session.Token.IsCancellationRequested) return false;

                var choice = choose();
                if (await Task.WhenAny(choice, save).WaitAsync(session.Token) == save && await save)
                    return accepted = true;
                return accepted = await choice.WaitAsync(session.Token) || required;
            }
            catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                timeout.Cancel();
                // an accepted transition holds admission until its caller ends the session or closes
                if (!accepted) session.Leaving = false;
            }
        }

        private bool HasPendingChanges() =>
            _dataState.GetChangedUserData() != null || _dataState.GetChangedSettingsData() != null ||
            _dataState.GetChangedTaskData().Count != 0 || _dataState.GetChangedProjectData().Count != 0 ||
            _dataState.GetChangedContextData().Count != 0;

        private async Task<bool> SavePendingChanges(ClientSession session, Task<bool>? running)
        {
            try
            {
                if (running != null) await running;
                session.Check();
                if (!HasPendingChanges()) return true;

                _dataState.SetCurrentSyncStatus(ESyncStatus.SyncInProgress);
                DataSyncResult result = new();
                while (HasPendingChanges())
                {
                    result = _dataHelper.CombineSyncResults(result, await PushSync(session));
                    session.Check();
                }
                _dataState.SetLastSyncResult(result);
                _dataState.SetCurrentSyncStatus(ESyncStatus.Synchronized);
                return true;
            }
            catch (Exception ex)
            {
                if (!session.Token.IsCancellationRequested)
                {
                    LogError(ex.Message);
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
            if (session.Leaving)
            {
                _dataState.SetCurrentSyncStatus(ESyncStatus.Synchronized);
                return;
            }

            DataSyncResult pullResult = await PullSync(session);
            session.Check();
            // then delete expired completed tasks, with the saved delay and the latest rows
            pushResult = _dataHelper.CombineSyncResults(pushResult, await _dataService.DeleteExpiredTasks());
            session.Check();

            var today = Clock.GetLocalNow().Date;
            // an acknowledged create can change grouping even when both copies already hold the new ID
            if (pushResult.NumRowsInserted > 0 || previousUserPageValues != GetUserPageValues() || PageRowsNeedRefresh(session, today))
                _dataService.UpdateAllWorkingDataAfterPull();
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

        private (string? FirstName, string? LastName, bool CleanUpImmediately, int CleanUpDelayDays, int DeleteDelayDays) GetUserPageValues()
        {
            var user = _dataState.GetCurrentUser()!;
            var settings = _dataState.GetUserSettings()!;
            return (user.FirstName, user.LastName, settings.CleanUpImmediately, settings.CleanUpDelayDays, settings.DeleteDelayDays);
        }

        private bool PageRowsNeedRefresh(ClientSession session, DateTime today)
        {
            var tasks = _dataState.GetTasks()!;
            var previousDate = session.LastPageDecisionDate ?? _dataState.GetLastSync().Date;
            return !SyncRowComparison.SameRows(tasks, _dataState.GetWorkingTasks()!, SyncRowComparison.SameValues) ||
                   !SyncRowComparison.SameRows(_dataState.GetProjects()!, _dataState.GetWorkingProjects()!, SyncRowComparison.SameValues) ||
                   !SyncRowComparison.SameRows(_dataState.GetContexts()!, _dataState.GetWorkingContexts()!, SyncRowComparison.SameValues) ||
                   (previousDate != today && tasks.Any(task => task.DueDate is DateTime due &&
                       DuePresentation(due, previousDate) != DuePresentation(due, today)));
        }

        // the web uses overdue colour as well as the three relative labels shared with WPF
        private static (bool Overdue, bool Yesterday, bool Today, bool Tomorrow) DuePresentation(DateTime due, DateTime date) =>
            (due < date, due == date.AddDays(-1), due == date, due == date.AddDays(1));

        private async Task<DataSyncResult> PushSync(ClientSession session)
        {
            DataSyncResult result = new();
            if (_dataState.GetChangedUserData() is UserDisplayModel user)
                result = _dataHelper.CombineSyncResults(result, await PushSyncableUserData(session, user));
            session.Check();
            if (_dataState.GetChangedSettingsData() is UserSettingsDisplayModel settings)
                result = _dataHelper.CombineSyncResults(result, await PushSyncableUserData(session, settings));
            session.Check();

            result = _dataHelper.CombineSyncResults(result, await PushRows(session, _dataState.GetChangedTaskData(), row => row.Clone()));
            session.Check();
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, _dataState.GetChangedProjectData(), row => row.Clone()));
            session.Check();
            var contexts = _dataState.GetChangedContextData();
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, contexts, row => row.Clone()));
            session.Check();
            if (contexts.Count == 0) _dataState.SetTempContextId(0);
            return result;
        }

        private async Task<DataSyncResult> PushRows<T>(ClientSession session, List<T> queue, Func<T, T> clone)
            where T : class, ISyncableData
        {
            DataSyncResult result = new();
            foreach (var queued in queue.ToArray())
            {
                if (!queue.Contains(queued)) continue;
                var sent = clone(queued);
                result = _dataHelper.CombineSyncResults(result, await PushSyncableData(session, sent, queued));
                session.Check();
                if (IsSameRevision(queued, sent))
                    queue.Remove(queued);
                else
                    queued.ServerLastUpdated = sent.ServerLastUpdated;
            }
            return result;
        }

        private static bool IsSameRevision(ISyncableData queued, ISyncableData sent) =>
            queued.ClientLastUpdated == sent.ClientLastUpdated && queued.Deleted == sent.Deleted;

        // process push at row level - user data
        private async Task<DataSyncResult> PushSyncableUserData(ClientSession session, ISyncableUserData userData)
        {
            DataSyncResult result = new();
            ISyncableUserData serverData = userData.DataType == ESyncableUserDataType.User ?
                await _userEndpoint.GetCurrentUserData() : await _userEndpoint.GetCurrentUserSettings();

            session.Check();

            // this push sends or drops the change as it is now; one made after this, while the request is out, stays queued
            DateTimeOffset madeAt = userData.ClientLastUpdated;

            // a change saved elsewhere after this one was made is kept (this sync's pull shows it here)
            if (QueuedChangeLoses(serverData, userData))
            {
                Dequeue(userData, madeAt);
                return result;
            }

            // only the request is stamped, so a failed attempt leaves the queued change as it was
            DateTimeOffset savedAt = DateTimeOffset.Now;
            switch (userData)
            {
                case UserDisplayModel changedClientUser:

                    UserModel sentUser = _mapper.Map<UserModel>(changedClientUser);
                    sentUser.ServerLastUpdated = savedAt;
                    await _userEndpoint.UpdateName(sentUser);
                    session.Check();
                    if (userData.ClientLastUpdated != madeAt)
                    {
                        _dataState.GetCurrentUser()!.ServerLastUpdated = savedAt;
                        if (_dataState.GetWorkingCurrentUser() is { } working)
                            working.ServerLastUpdated = savedAt;
                        session.PushedUser = true;
                        result.NumRowsUpdated++;
                        break;
                    }

                    UserDisplayModel savedUser = _dataState.GetCurrentUser()!.Clone();
                    (savedUser.FirstName, savedUser.LastName) = (sentUser.FirstName, sentUser.LastName);
                    (savedUser.ClientLastUpdated, savedUser.ServerLastUpdated) = (sentUser.ClientLastUpdated, savedAt);
                    ShowUser(savedUser);
                    session.PushedUser = true;
                    result.NumRowsUpdated++;

                    break;

                case UserSettingsDisplayModel changedClientSettings:

                    UserSettingsModel sentSettings = _mapper.Map<UserSettingsModel>(changedClientSettings);
                    sentSettings.ServerLastUpdated = savedAt;
                    await _userEndpoint.UpdateUserSettings(sentSettings);
                    session.Check();
                    if (userData.ClientLastUpdated != madeAt)
                    {
                        _dataState.GetUserSettings()!.ServerLastUpdated = savedAt;
                        if (_dataState.GetWorkingUserSettings() is { } working)
                            working.ServerLastUpdated = savedAt;
                        session.PushedSettings = true;
                        result.NumRowsUpdated++;
                        break;
                    }

                    UserSettingsDisplayModel savedSettings = _mapper.Map<UserSettingsDisplayModel>(sentSettings);
                    savedSettings.ServerLastUpdated = savedAt;
                    ShowSettings(savedSettings);
                    session.PushedSettings = true;
                    result.NumRowsUpdated++;

                    break;
            }

            // a change made while the request was out is sent by the next sync, against the row as saved here
            userData.ServerLastUpdated = savedAt;
            Dequeue(userData, madeAt);
            return result;
        }

        // takes a sent or dropped change off the queue, unless it was changed again after it was sent
        private void Dequeue(ISyncableUserData queued, DateTimeOffset madeAt)
        {
            if (queued.ClientLastUpdated != madeAt) return;
            if (queued.DataType == ESyncableUserDataType.User) _dataState.SetChangedUserData(null);
            else _dataState.SetChangedSettingsData(null);
        }

        // a queued name or settings change loses only to a change saved elsewhere since this device last loaded or saved
        // the row, and then only if that change was made later. the first test needs no clock, so a device whose clock
        // differs from the server's still saves an edit made against the row it holds.
        private static bool QueuedChangeLoses(ISyncableUserData serverRow, ISyncableUserData queued) =>
            serverRow.ServerLastUpdated != queued.ServerLastUpdated && serverRow.ClientLastUpdated > queued.ClientLastUpdated;

        private void ShowUser(UserDisplayModel user)
        {
            _dataState.SetCurrentUser(user);
            if (_dataState.GetWorkingCurrentUser() is not UserDisplayModel workingUser) return;
            if (_dataHelper.HasUserDataChanged(workingUser)) _dataState.SetWorkingCurrentUser(user.Clone());
            else (workingUser.ServerLastUpdated, workingUser.ClientLastUpdated) = (user.ServerLastUpdated, user.ClientLastUpdated);
        }

        // as ShowUser, for settings; cleanup reads these, so it follows the saved delays
        private void ShowSettings(UserSettingsDisplayModel settings)
        {
            _dataState.SetUserSettings(settings);
            if (_dataState.GetWorkingUserSettings() is not UserSettingsDisplayModel workingSettings) return;
            if (_dataHelper.HasSettingsDataChanged(workingSettings)) _dataState.SetWorkingUserSettings(settings.Clone());
            else (workingSettings.ServerLastUpdated, workingSettings.ClientLastUpdated) = (settings.ServerLastUpdated, settings.ClientLastUpdated);
        }

        // process push at row level - task/project/context data
        private async Task<DataSyncResult> PushSyncableData(ClientSession session, ISyncableData data, ISyncableData queued)
        {
            DataSyncResult result = new();

            if (data.Id == null && data.Deleted.HasValue)
            {
                // was deleted locally before pushed to server; ignore
                return result;
            }

            if (data.Id == null) // doesn't exist on server; insert
            {
                if (data.ServerLastUpdated == DateTimeOffset.MinValue)
                    data.ServerLastUpdated = DateTimeOffset.Now;

                session.Creating = queued;
                try
                {
                    switch (data.DataType)
                    {
                        case ESyncableDataType.Task:
                            await PushNewTask(session, (TaskDisplayModel)data, (TaskDisplayModel)queued);
                            break;
                        case ESyncableDataType.Project:
                            await PushNewProject(session, (ProjectDisplayModel)data, (ProjectDisplayModel)queued);
                            break;
                        case ESyncableDataType.Context:
                            await PushNewContext(session, (ContextDisplayModel)data, (ContextDisplayModel)queued);
                            break;
                    }
                }
                finally
                {
                    session.Creating = null;
                }

                result.NumRowsInserted++;
            }
            else if (data.Deleted.HasValue) // delete
            {
                switch (data.DataType)
                {
                    case ESyncableDataType.Task:

                        // needs only the ID; the server accepts a task that is already gone
                        await _taskEndpoint.DeleteTask(_mapper.Map<TaskModel>((TaskDisplayModel)data));

                        break;

                    case ESyncableDataType.Project:

                        ProjectModel? serverProject = await _projectEndpoint.GetProjectById((int)data.Id);
                        session.Check();
                        if (serverProject != null) await _projectEndpoint.DeleteProject(serverProject);
                        
                        break;

                    case ESyncableDataType.Context:

                        ContextModel? serverContext = await _contextEndpoint.GetContextById((int)data.Id);
                        session.Check();
                        if (serverContext != null) await _contextEndpoint.DeleteContext(serverContext);

                        break;
                }
                        
                result.NumRowsDeleted++;
            }
            else // update
            {
                switch (data.DataType)
                {
                    case ESyncableDataType.Task:

                        TaskModel serverTask = await _taskEndpoint.GetTaskById((int)data.Id);
                        session.Check();
                        if (!queued.Deleted.HasValue) ((TaskDisplayModel)data).ValueAssign((TaskDisplayModel)queued);
                        if (serverTask.ClientLastUpdated > data.ServerLastUpdated)
                        {
                            // conflict - server data is newer than client
                            // server wins; ignore changes and just update time
                            serverTask.ServerLastUpdated = DateTimeOffset.Now;
                            serverTask.ClientLastUpdated = data.ServerLastUpdated;
                            await _taskEndpoint.UpdateTask(serverTask);
                            session.Check();
                            // the lookup found a change from another device before this write was sent
                            if (!queued.Deleted.HasValue) data.ClientLastUpdated = queued.ClientLastUpdated;
                        }
                        else // client data is newer than server
                        {
                            data.ServerLastUpdated = DateTimeOffset.Now;
                            var sent = _mapper.Map<TaskModel>(data);
                            await _taskEndpoint.UpdateTask(sent);
                            session.Check();

                            session.PushedTasks.Add(sent);
                            var rows = _dataState.GetTasks()!;
                            int index = rows.FindIndex(x => x.Id == data.Id);
                            if (index >= 0)
                            {
                                if (IsSameRevision(queued, data)) rows[index] = (TaskDisplayModel)data;
                                else rows[index].ServerLastUpdated = data.ServerLastUpdated;
                            }
                            var page = _dataState.GetWorkingTasks()!.Find(x => x.Id == data.Id);
                            if (page != null) page.ServerLastUpdated = data.ServerLastUpdated;

                            result.NumRowsUpdated++;
                        }
                        break;

                    case ESyncableDataType.Project:

                        ProjectModel serverProject = await _projectEndpoint.GetProjectById((int)data.Id);
                        session.Check();
                        if (!queued.Deleted.HasValue) ((ProjectDisplayModel)data).ValueAssign((ProjectDisplayModel)queued);
                        if (serverProject.ClientLastUpdated > data.ServerLastUpdated)
                        {
                            // conflict - server data is newer than client
                            // server wins; ignore changes and just update time
                            serverProject.ServerLastUpdated = DateTimeOffset.Now;
                            serverProject.ClientLastUpdated = data.ServerLastUpdated;
                            await _projectEndpoint.UpdateProject(serverProject);
                            session.Check();
                            // the lookup found a change from another device before this write was sent
                            if (!queued.Deleted.HasValue) data.ClientLastUpdated = queued.ClientLastUpdated;
                        }
                        else // client data is newer than server
                        {
                            data.ServerLastUpdated = DateTimeOffset.Now;
                            var sent = _mapper.Map<ProjectModel>(data);
                            await _projectEndpoint.UpdateProject(sent);
                            session.Check();

                            session.PushedProjects.Add(sent);
                            var rows = _dataState.GetProjects()!;
                            int index = rows.FindIndex(x => x.Id == data.Id);
                            if (index >= 0)
                            {
                                if (IsSameRevision(queued, data)) rows[index] = (ProjectDisplayModel)data;
                                else rows[index].ServerLastUpdated = data.ServerLastUpdated;
                            }
                            var page = _dataState.GetWorkingProjects()!.Find(x => x.Id == data.Id);
                            if (page != null) page.ServerLastUpdated = data.ServerLastUpdated;

                            result.NumRowsUpdated++;
                        }
                        break;

                    case ESyncableDataType.Context:

                        ContextModel serverContext = await _contextEndpoint.GetContextById((int)data.Id);
                        session.Check();
                        if (!queued.Deleted.HasValue) ((ContextDisplayModel)data).ValueAssign((ContextDisplayModel)queued);
                        if (serverContext.ClientLastUpdated > data.ServerLastUpdated)
                        {
                            // conflict - server data is newer than client
                            // server wins; ignore changes and just update time
                            serverContext.ServerLastUpdated = DateTimeOffset.Now;
                            serverContext.ClientLastUpdated = data.ServerLastUpdated;
                            await _contextEndpoint.UpdateContext(serverContext);
                            session.Check();
                            // the lookup found a change from another device before this write was sent
                            if (!queued.Deleted.HasValue) data.ClientLastUpdated = queued.ClientLastUpdated;
                        }
                        else // client data is newer than server
                        {
                            data.ServerLastUpdated = DateTimeOffset.Now;
                            var sent = _mapper.Map<ContextModel>(data);
                            await _contextEndpoint.UpdateContext(sent);
                            session.Check();

                            session.PushedContexts.Add(sent);
                            var rows = _dataState.GetContexts()!;
                            int index = rows.FindIndex(x => x.Id == data.Id);
                            if (index >= 0)
                            {
                                if (IsSameRevision(queued, data)) rows[index] = (ContextDisplayModel)data;
                                else rows[index].ServerLastUpdated = data.ServerLastUpdated;
                            }
                            var page = _dataState.GetWorkingContexts()!.Find(x => x.Id == data.Id);
                            if (page != null) page.ServerLastUpdated = data.ServerLastUpdated;

                            result.NumRowsUpdated++;
                        }
                        break;
                }
            }

            return result;
        }

        private async Task PushNewTask(ClientSession session, TaskDisplayModel sent, TaskDisplayModel queued)
        {
            var acknowledged = await _taskEndpoint.AddTask(
                _mapper.Map<TaskModel>(sent), _dataState.GetCurrentUser()!.Id);
            session.Check();
            var tempId = sent.TempLocalId;
            bool newer = queued.ClientLastUpdated != sent.ClientLastUpdated || queued.Deleted != sent.Deleted;
            if (tempId.HasValue)
            {
                AcknowledgeNewTask(_dataState.GetTasks()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                AcknowledgeNewTask(_dataState.GetWorkingTasks()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
            }
            AcknowledgeNewTask(queued, acknowledged, newer);
            if (!newer) sent.ClientLastUpdated = queued.ClientLastUpdated;
            sent.ServerLastUpdated = acknowledged.ServerLastUpdated;
            if (newer) session.PushedTasks.Add(acknowledged);
        }

        private static void AcknowledgeNewTask(TaskDisplayModel? row, TaskModel acknowledged, bool keepRevision)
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

        private async Task PushNewProject(ClientSession session, ProjectDisplayModel sent, ProjectDisplayModel queued)
        {
            var acknowledged = await _projectEndpoint.AddProject(
                _mapper.Map<ProjectModel>(sent), _dataState.GetCurrentUser()!.Id);
            session.Check();
            var tempId = sent.TempLocalId;
            bool newer = queued.ClientLastUpdated != sent.ClientLastUpdated || queued.Deleted != sent.Deleted;
            if (tempId.HasValue)
            {
                AcknowledgeNewProject(_dataState.GetProjects()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                AcknowledgeNewProject(_dataState.GetWorkingProjects()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
            }
            AcknowledgeNewProject(queued, acknowledged, newer);
            if (!newer) sent.ClientLastUpdated = queued.ClientLastUpdated;
            sent.ServerLastUpdated = acknowledged.ServerLastUpdated;
            if (newer) session.PushedProjects.Add(acknowledged);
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

        private async Task PushNewContext(ClientSession session, ContextDisplayModel sent, ContextDisplayModel queued)
        {
            var acknowledged = await _contextEndpoint.AddContext(
                _mapper.Map<ContextModel>(sent), _dataState.GetCurrentUser()!.Id);
            session.Check();
            var tempId = sent.TempLocalId;
            bool newer = queued.ClientLastUpdated != sent.ClientLastUpdated || queued.Deleted != sent.Deleted;
            if (tempId.HasValue)
            {
                AcknowledgeNewContext(_dataState.GetContexts()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
                AcknowledgeNewContext(_dataState.GetWorkingContexts()!.Find(x => x.TempLocalId == tempId), acknowledged, newer);
            }
            AcknowledgeNewContext(queued, acknowledged, newer);
            if (!newer) sent.ClientLastUpdated = queued.ClientLastUpdated;
            sent.ServerLastUpdated = acknowledged.ServerLastUpdated;
            session.PushedContexts.Add(acknowledged);
            if (acknowledged.Id is int createdId) session.CreatedContextIds.Add(createdId);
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
        private async Task<DataSyncResult> PullSync(ClientSession session)
        {
            DataSyncResult pullResult = new();

            // user data
            UserModel serverUser = await _userEndpoint.GetCurrentUserData();
            session.Check();
            if (serverUser.ServerLastUpdated >= _dataState.GetLastSync()) // remote changes have occurred
            {
                await PullSyncableUserData(session, serverUser);
                session.Check();
            }
            session.PushedUser = false; // no longer needed for reference

            // settings data
            UserSettingsModel serverSettings = await _userEndpoint.GetCurrentUserSettings();
            session.Check();
            if (serverSettings.ServerLastUpdated >= _dataState.GetLastSync()) // remote changes have occurred
            {
                await PullSyncableUserData(session, serverSettings);
                session.Check();
            }
            session.PushedSettings = false; // no longer needed for reference

            // task data
            DataSyncResult tasksPullResult = new();
            bool tasksChanged = false;
            List<TaskModel> serverTasks = await _taskEndpoint.GetAllTasksForUser();
            session.Check();
            var changedRemoteTaskRows = serverTasks.Where(
                x => x.ServerLastUpdated >= _dataState.GetLastSync()).ToList();

            // handle local inserts/updates (originating from another client)
            foreach (var serverTask in changedRemoteTaskRows)
            {
                DataSyncResult serverTaskResult = PullSyncableData(session, _mapper.Map<TaskDisplayModel>(serverTask), ref tasksChanged);
                tasksPullResult = _dataHelper.CombineSyncResults(tasksPullResult, serverTaskResult);
            }

            // handle local deletions (originating from another client)
            DataSyncResult taskDeletionResult = await PullServerDataDeletions(session, ESyncableDataType.Task);
            session.Check();
            tasksPullResult = _dataHelper.CombineSyncResults(tasksPullResult, taskDeletionResult); 

            // cleanup temp push history
            session.PushedTasks.Clear();

            if (tasksChanged || tasksPullResult.NumRowsDeleted > 0)
                _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
            if (_dataHelper.SyncChangesDetected(tasksPullResult))
                pullResult = _dataHelper.CombineSyncResults(pullResult, tasksPullResult);

            // project data
            DataSyncResult projectsPullResult = new();
            bool projectsChanged = false;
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
            DataSyncResult projectDeletionResult = await PullServerDataDeletions(session, ESyncableDataType.Project);
            session.Check();
            projectsPullResult = _dataHelper.CombineSyncResults(projectsPullResult, projectDeletionResult);

            // cleanup temp push history
            session.PushedProjects.Clear();

            if (projectsChanged || projectsPullResult.NumRowsDeleted > 0)
                _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Projects));
            if (_dataHelper.SyncChangesDetected(projectsPullResult))
                pullResult = _dataHelper.CombineSyncResults(pullResult, projectsPullResult);

            // context data
            DataSyncResult contextsPullResult = new();
            bool contextsChanged = false;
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
            DataSyncResult contextDeletionResult = await PullServerDataDeletions(session, ESyncableDataType.Context);
            session.Check();
            contextsPullResult = _dataHelper.CombineSyncResults(contextsPullResult, contextDeletionResult);

            // cleanup temp push history
            session.PushedContexts.Clear();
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
                if (userData.DataType == ESyncableUserDataType.User && !session.PushedUser ||
                    userData.DataType == ESyncableUserDataType.Settings && !session.PushedSettings)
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
                case ESyncableDataType.Task:

                    // skip rows this sync just updated; creates aren't recorded, so the server's stored values are read back
                    var pushedServerTask = session.PushedTasks.Where(x => x.Id == data.Id);
                    if (pushedServerTask.Any()) return result;

                    TaskDisplayModel displayServerTask = (TaskDisplayModel)data;
                    TaskDisplayModel? clientTask = _dataState.GetTasks()!.Where(
                        x => x.Id == displayServerTask.Id).FirstOrDefault();

                    if (clientTask == null) // insert
                    {
                        if (_dataState.GetChangedTaskData().Exists(x => x.Id == data.Id && x.Deleted.HasValue)) return result;
                        _dataState.GetTasks()!.Add(displayServerTask.Clone());
                        changed = true;
                        result.NumRowsInserted++;
                    }
                    else // update
                    {
                        int i = _dataState.GetTasks()!.IndexOf(clientTask);
                        changed |= !SyncRowComparison.SameValues(clientTask, displayServerTask);
                        _dataState.GetTasks()![i] = displayServerTask;
                        result.NumRowsUpdated++;
                    }

                    break;

                case ESyncableDataType.Project:

                    // skip rows this sync just updated; creates aren't recorded, so the server's stored values are read back
                    var pushedServerProject = session.PushedProjects.Where(x => x.Id == data.Id);
                    if (pushedServerProject.Any()) return result; 

                    ProjectDisplayModel displayServerProject = (ProjectDisplayModel)data;
                    ProjectDisplayModel? clientProject = _dataState.GetProjects()!.Where(
                        x => x.Id == displayServerProject.Id).FirstOrDefault();

                    if (clientProject == null) // insert
                    {
                        if (_dataState.GetChangedProjectData().Exists(x => x.Id == data.Id && x.Deleted.HasValue)) return result;
                        _dataState.GetProjects()!.Add(displayServerProject.Clone());
                        changed = true;
                        result.NumRowsInserted++;
                    }
                    else // update
                    {
                        int i = _dataState.GetProjects()!.IndexOf(clientProject);
                        changed |= !SyncRowComparison.SameValues(clientProject, displayServerProject);
                        _dataState.GetProjects()![i] = displayServerProject;
                        result.NumRowsUpdated++;
                    }
                    break;

                case ESyncableDataType.Context:

                    if (_dataState.GetChangedContextData().Any(x => x.Id == data.Id && x.Deleted.HasValue)) return result;

                    ContextDisplayModel displayServerContext = (ContextDisplayModel)data;
                    ContextDisplayModel? clientContext = _dataState.GetContexts()!.Find(x => x.Id == data.Id);
                    ContextModel? pushedServerContext = session.PushedContexts.Find(x => x.Id == data.Id);
                    bool restoreCreated = clientContext == null && data.Id is int id && session.CreatedContextIds.Contains(id);
                    if (pushedServerContext != null && !restoreCreated) return result;

                    if (clientContext == null) // insert
                    {
                        if (pushedServerContext == null) result.NumRowsInserted++;
                        else displayServerContext.UserId ??= pushedServerContext.UserId;
                        _dataState.GetContexts()!.Add(displayServerContext.Clone());
                        changed = true;
                    }
                    else // update
                    {
                        int i = _dataState.GetContexts()!.IndexOf(clientContext);
                        changed |= !SyncRowComparison.SameValues(clientContext, displayServerContext);
                        _dataState.GetContexts()![i] = displayServerContext;
                        result.NumRowsUpdated++;
                    }
                    break;
                default:
                    break;
            }

            return result;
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
                case ESyncableDataType.Task:

                    List<TaskModel> serverTasks = await _taskEndpoint.GetAllTasksForUser();
                    session.Check();

                    foreach (var clientDisplayTask in _dataState.GetTasks()!.ToList())
                    {
                        bool keep = clientDisplayTask.Id == null
                            ? clientDisplayTask.TempLocalId is int tempId && _dataState.GetChangedTaskData().Exists(x => IsLiveCreate(x, tempId))
                            : serverTasks.Exists(x => x.Id == clientDisplayTask.Id);
                        if (!keep)
                        {
                            _dataState.GetTasks()!.Remove(clientDisplayTask);
                            pullDeletionsResult.NumRowsDeleted++;
                        }
                    }

                    break;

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
                            clientProjects.Remove(clientDisplayProject);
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
                            _dataState.GetContexts()!.Remove(clientDisplayContext);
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
