using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService
    {
        private void HandleTaskViewChanges(TaskDisplayModel task)
        {
            if (task.CleanedUp)
            {
                task.InboxIndex = task.TodayIndex = task.ProjectIndex = task.ContextIndex = null;
                return;
            }
            if (task.ProjectId != null && task.ContextId != null) task.InboxIndex = null;
            if (!TodayEligible(task)) task.TodayIndex = null;
            else task.TodayIndex ??= NextIndex(_dataState.GetWorkingTasks()!, x => x.TodayIndex);
        }

        // the server records its own completion date, in UTC, once it receives the change
        private void HandleTaskCompletedChanged(TaskDisplayModel task)
        {
            if (task.Completed)
            {
                // only when it is checked off here, so an older completion keeps the date it has (or lacks)
                if (task.DateCompleted == null) task.DateCompleted = DateTime.UtcNow;
                if (_dataState.GetChangedSettingsData() == null && _dataState.GetUserSettings()!.CleanUpImmediately)
                    task.CleanedUp = true;
                return;
            }

            task.DateCompleted = null;
            if (!task.CleanedUp) return;

            // cleaning up removed the task from its lists; return it to the end of each
            task.CleanedUp = false;
            if (task.ProjectId == null || task.ContextId == null)
            {
                task.InboxIndex = NextIndex(_dataState.GetWorkingTasks()!, x => x.InboxIndex);
            }
            if (task.ProjectId != null)
            {
                task.ProjectIndex = NextIndex(_dataState.GetWorkingTasks()!.Where(x => x.ProjectId == task.ProjectId), x => x.ProjectIndex);
            }
            if (task.ContextId != null)
            {
                task.ContextIndex = NextIndex(_dataState.GetWorkingTasks()!.Where(x => x.ContextId == task.ContextId), x => x.ContextIndex);
            }
        }

        private void ApplyAssignment(TaskDisplayModel task, bool project, int? id, string? name)
        {
            var rows = _dataState.GetWorkingTasks()!;
            if (project)
            {
                (task.ProjectId, task.ProjectName) = (id, name);
                task.ProjectIndex = name == null ? null : NextIndex(rows.Where(row => row.ProjectId == id && (id != null || row.ProjectName == name)), row => row.ProjectIndex);
            }
            else
            {
                (task.ContextId, task.ContextName) = (id, name);
                task.ContextIndex = name == null ? null : NextIndex(rows.Where(row => row.ContextId == id && (id != null || row.ContextName == name)), row => row.ContextIndex);
                if (name != null) LogInformation($"{task.TaskName}: new ContextId is {id}, contextName {name}");
            }

            if (name == null && !task.CleanedUp && task.InboxIndex == null)
                task.InboxIndex = NextIndex(rows, row => row.InboxIndex);
        }

        private int? ResolveSavedParent(bool project, string? name) => project
            ? _dataState.GetWorkingProjects()?.Find(row => row.ProjectName == name)?.Id
            : _dataState.GetWorkingContexts()?.Find(row => row.ContextName == name)?.Id;

        private string? SavedParentName(bool project, int? id) => id == null ? null : project
            ? _dataState.GetWorkingProjects()?.Find(row => row.Id == id)?.ProjectName
            : _dataState.GetWorkingContexts()?.Find(row => row.Id == id)?.ContextName;

        // another device can rename or delete what was picked, and its name can go to another, so only one that isn't saved yet, without
        // an ID, goes by name
        private void AssignPicked(TaskDisplayModel task, bool project)
        {
            var (id, name) = project ? (task.ProjectId, task.ProjectName) : (task.ContextId, task.ContextName);
            if (id == null && name == null) return;
            if (id == null) id = ResolveSavedParent(project, name);
            else if ((name = SavedParentName(project, id)) == null) id = null;
            ApplyAssignment(task, project, id, name);
        }

        // removing a task leaves a gap in the positions, so they only order a list: a new task goes after the highest
        internal static int NextIndex(IEnumerable<TaskDisplayModel> tasks, Func<TaskDisplayModel, int?> index) => (tasks.Max(index) ?? -1) + 1;

        private static readonly string[] TaskRanks = [nameof(TaskModel.InboxIndex), nameof(TaskModel.TodayIndex),
            nameof(TaskModel.ProjectIndex), nameof(TaskModel.ContextIndex)];

        private TaskDisplayModel ProjectTask(TaskDisplayModel basis)
        {
            var task = basis.Clone();
            Session.ProjectTask(EditIdentity(basis) ?? basis, basis, task);
            if (task.ProjectId is int project)
                task.ProjectName = Session.RenameStamps.GetValueOrDefault((typeof(ProjectDisplayModel), project))?.Name.Value as string
                    ?? _dataState.GetProjects()?.Find(row => row.Id == project)?.ProjectName ?? task.ProjectName;
            if (task.ContextId is int context)
                task.ContextName = Session.RenameStamps.GetValueOrDefault((typeof(ContextDisplayModel), context))?.Name.Value as string
                    ?? _dataState.GetContexts()?.Find(row => row.Id == context)?.ContextName ?? task.ContextName;
            ScalarChange.ClearChanges(task);
            return task;
        }

        private bool UpdateWorkingTasksFromDataState(bool force = false)
        {
            var rows = _dataState.GetTasks()!.ConvertAll(ProjectTask);
            if (!force && _dataState.GetWorkingTasks() is { } current && SyncRowComparison.KeepRows(rows, current, SyncRowComparison.SameContent))
                return false;
            _dataState.SetWorkingTasks(rows);
            return true;
        }

        void IDataServiceInternal.PublishTaskCreate(TaskDisplayModel queued, TaskDisplayModel saved)
        {
            var working = _dataState.GetWorkingTasks()!;
            var draft = working.Find(row => row.Id == null && row.TempLocalId == queued.TempLocalId);
            working.RemoveAll(row => row.Id == saved.Id);
            if (queued.Deleted.HasValue)
            {
                if (draft != null) working.Remove(draft);
                return;
            }
            var projected = ProjectTask(saved);
            if (draft == null) working.Add(projected);
            else draft.ValueAssign(projected);
        }

        public ScalarEdit? CaptureTaskField(TaskDisplayModel working, string field, object? value)
        {
            if (!ValidTaskValue(field, value)) return null;
            if (field == nameof(TaskModel.TaskName)) value = ((string)value!).Trim();
            var session = Session;
            lock (session.Gate)
            {
                var edit = CaptureEdit(session, working, new ScalarChange(field, working[field], value));
                if (edit != null && TaskRanks.Contains(field))
                {
                    var applies = RankMembership(working, field);
                    edit.TaskGuard = basis =>
                    {
                        // a drop can follow a pending assignment or a star that placed the task in this list
                        var membership = basis.Clone();
                        foreach (var pending in edit.Row.Fields.Values)
                            if (!TaskRanks.Contains(pending.Field) && pending.TaskGuard?.Invoke(basis) != false)
                                membership[pending.Field] = pending.Value!;
                        return applies(membership);
                    };
                }
                return edit;
            }
        }

        public ScalarEdit? CaptureTaskAssignment(TaskDisplayModel working, bool project, int? id) =>
            CaptureTaskField(working, project ? nameof(TaskModel.ProjectId) : nameof(TaskModel.ContextId), id);

        public ScalarEdit?[] CaptureTaskRanks(string rank, IEnumerable<(TaskDisplayModel Row, int Position)> changes)
        {
            var session = Session;
            lock (session.Gate)
                return session == Session && TaskRanks.Contains(rank)
                    ? changes.Select(change => CaptureTaskField(change.Row, rank, change.Position)).ToArray() : [];
        }

        public void AdmitTaskRanks(IEnumerable<ScalarEdit?> batch)
        {
            var session = Session;
            bool changed = false;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                foreach (var edit in batch)
                    if (edit?.Session == session && !edit.Row.Ended && FindWorkingRow(edit.Row) is TaskDisplayModel task)
                        changed |= AdmitTaskEdit(edit, task);
            }
            _dataState.PublishSave(session);
            if (changed) _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
        }

        private static Func<TaskDisplayModel, bool> RankMembership(TaskDisplayModel working, string rank)
        {
            var (project, context) = (working.ProjectId, working.ContextId);
            return rank switch
            {
                nameof(TaskModel.ProjectIndex) => row => !row.CleanedUp && row.ProjectId == project,
                nameof(TaskModel.ContextIndex) => row => !row.CleanedUp && row.ContextId == context,
                nameof(TaskModel.InboxIndex) => row => !row.CleanedUp && (row.ProjectId == null || row.ContextId == null),
                _ => TodayEligible
            };
        }

        private static bool TodayEligible(TaskDisplayModel row) => !row.CleanedUp &&
            (row.DateCompleted == null || row.DateCompleted == DateTime.Now.Date) &&
            (row.Starred || row.DueDate <= DateTime.Now.Date);

        private void RemoveDeletedParent(TaskDisplayModel task, string field, int? deletedId)
        {
            // an edit still waiting on the row goes first
            UpdateTaskData(task);
            var session = Session;
            object? saved;
            lock (session.Gate) saved = FindRow(_dataState.GetTasks(), task)?[field];
            // a parent this device doesn't know the task in was given to it on another device, and stays. the saved one can
            // be an earlier parent, when the task was put in the deleted one here and that hasn't been confirmed
            AdmitAutomaticTaskEdit(task, field, null, row => row[field] is not int parent || parent == deletedId || Equals(parent, saved));
        }

        private void AdmitAutomaticTaskEdit(TaskDisplayModel working, string field, object? value, Func<TaskDisplayModel, bool> guard)
        {
            var session = Session;
            lock (session.Gate)
            {
                if (session != Session) return;
                using var edit = CaptureTaskField(working, field, value);
                if (edit == null) return;
                edit.TaskGuard = guard;
                AdmitEdit(edit);
            }
            _dataState.PublishSave(session);
        }

        private bool AdmitTaskEdit(ScalarEdit edit, TaskDisplayModel working, bool relabel = false)
        {
            var session = edit.Session;
            var field = edit.Change.PropertyName!;
            if (edit.Settled || !ValidTaskValue(field, edit.Change.Value) || FindRow(_dataState.GetTasks(), working) is not { } basis)
                return false;

            var projected = ProjectTask(basis);
            if (TaskRanks.Contains(field) && edit.TaskGuard?.Invoke(projected) == false) return false;
            if (Equals(projected[field], edit.Change.Value) &&
                !(field == nameof(projected.ProjectId) && projected is { ProjectId: null, ProjectName: not null }) &&
                !(field == nameof(projected.ContextId) && projected is { ContextId: null, ContextName: not null }))
            {
                session.Admit(edit, false);
                edit.Row.AcceptedOrders[field] = Math.Max(edit.Order, edit.Row.AcceptedOrders.GetValueOrDefault(field));
                return false;
            }

            session.Admit(edit, true);
            if (edit.Row.Fields.GetValueOrDefault(field)?.Mutation != edit.Order) return false;
            var task = projected.Clone();
            task[field] = edit.Change.Value!;
            if (field == nameof(task.Completed)) HandleTaskCompletedChanged(task);
            var project = field is nameof(task.ProjectName) or nameof(task.ProjectId);
            var context = field is nameof(task.ContextName) or nameof(task.ContextId);
            if (!relabel && (project || context))
            {
                var label = project ? nameof(task.ProjectName) : nameof(task.ContextName);
                var idField = project ? nameof(task.ProjectId) : nameof(task.ContextId);
                var id = (int?)task[idField];
                var name = (string?)task[label];
                if (field == label) id = ResolveSavedParent(project, name);
                else name = SavedParentName(project, id);
                ApplyAssignment(task, project, id, name);
                session.Record(edit, field == label ? idField : label, task[field == label ? idField : label]);
            }
            if (!relabel && field != nameof(task.TaskName) && !TaskRanks.Contains(field)) HandleTaskViewChanges(task);
            Func<TaskDisplayModel, bool>? cleanupGuard = field == nameof(task.CleanedUp) ? edit.TaskGuard : null;
            if (field == nameof(task.Completed) && task.CleanedUp && !projected.CleanedUp)
            {
                // a local check-off can clean up in its own PUT while its placement is still current
                var (completed, date) = (basis.Completed, basis.DateCompleted);
                cleanupGuard = row => !row.Completed || (completed && row.DateCompleted == date);
            }
            if (cleanupGuard is { } completionGuard)
            {
                var (projectId, contextId) = (projected.ProjectId, projected.ContextId);
                cleanupGuard = row => completionGuard(row) &&
                    ParentId(edit.Row, nameof(row.ProjectId), row.ProjectId) == projectId &&
                    ParentId(edit.Row, nameof(row.ContextId), row.ContextId) == contextId;
                if (field == nameof(task.CleanedUp))
                    edit.Row.Fields[field] = edit.Row.Fields[field] with { TaskGuard = cleanupGuard };
            }
            foreach (var derived in TaskRanks.Concat([nameof(task.CleanedUp), nameof(task.DateCompleted)]))
                if (!relabel && derived != field && (!Equals(projected[derived], task[derived]) ||
                    (project && derived == nameof(task.ProjectIndex)) ||
                    (context && derived == nameof(task.ContextIndex))))
                    session.Record(edit, derived, task[derived], taskGuard: derived == nameof(task.DateCompleted) ? null : cleanupGuard);
            if (field == nameof(task.Completed) && !task.Completed && (basis.Completed || edit.Row.DoneMayBeStored))
                edit.Row.Reopen = edit.Row.Fields.Values.Where(value => value.Mutation == edit.Order).ToArray();
            var queue = _dataState.GetChangedTaskData();
            var queued = FindRow(queue, working);
            if (queued == null) queue.Add(queued = new() { Id = working.Id });
            if (queued.Id.HasValue)
            {
                if (project || field == nameof(task.ProjectIndex))
                    (queued.ProjectId, queued.ProjectName, queued.ProjectIndex) = (task.ProjectId, task.ProjectName, task.ProjectIndex);
                if (context || field == nameof(task.ContextIndex))
                    (queued.ContextId, queued.ContextName, queued.ContextIndex) = (task.ContextId, task.ContextName, task.ContextIndex);
            }
            session.Restamp(queued);
            ScalarChange.ClearChanges(task);
            working.ValueAssign(task);
            return true;
        }

        void IDataServiceInternal.ConfirmParentLink(ClientSession session, ICollectionDisplayModel parent)
        {
            bool project = parent is ProjectDisplayModel;
            var field = project ? nameof(TaskModel.ProjectId) : nameof(TaskModel.ContextId);
            var tasks = project ? ProjectTasks(null, parent.Name) : ContextTasks(null, parent.Name);
            foreach (var task in tasks)
            {
                if (EditIdentity(task) is not { } identity) continue;
                using var edit = session.Capture(typeof(TaskDisplayModel), identity, new ScalarChange(field, null, parent.Id));
                AdmitTaskEdit(edit, task);
            }
        }

        private static int? ParentId(EditedRow row, string field, int? confirmed) =>
            row.Fields.TryGetValue(field, out var pending) ? (int?)pending.Value : confirmed;

        private static bool ValidTaskValue(string field, object? value) => field switch
        {
            nameof(TaskModel.TaskName) => !string.IsNullOrWhiteSpace(value as string),
            nameof(TaskModel.Completed) or nameof(TaskModel.Starred) or nameof(TaskModel.CleanedUp) => value is bool,
            nameof(TaskModel.ProjectName) or nameof(TaskModel.ContextName) => value is null or string,
            nameof(TaskModel.DueDate) => value is null or DateTime,
            _ => (TaskRanks.Contains(field) || field is nameof(TaskModel.ProjectId) or nameof(TaskModel.ContextId)) && value is null or int
        };

        // a completed task is deleted once more whole days than the delete delay have passed since its completion;
        // completion dates are UTC, so the age is the same in every time zone and across daylight saving
        private static bool IsExpired(TaskDisplayModel task, int deleteDelayDays) =>
            task.Completed && task.DateCompleted is DateTime completed && (DateTime.UtcNow - completed).Days > deleteDelayDays;

        private TaskDisplayModel? QueuedChange(TaskDisplayModel task) => task.Id == null
            ? _dataState.GetChangedTaskData().Find(x => x.TempLocalId == task.TempLocalId)
            : _dataState.GetChangedTaskData().Find(x => x.Id == task.Id);

        private static bool IsAssignedToCollection(int? taskCollectionId, string? taskCollectionName, int? id, string name) =>
            id.HasValue ? taskCollectionId == id : taskCollectionId == null && taskCollectionName == name;

        // manages completed task cleanedUp status; for use prior to each sync (expired tasks are deleted during it)
        void IDataServiceInternal.PerformCompletedTaskCleanup()
        {
            // the settings as saved or waiting to be (the page's copy can hold an emptied field's 0, which is never saved)
            var userSettings = _dataState.GetUserSettings()!;
            // a changed delay applies once it is saved, so a change made later on another device isn't undercut by it
            var completedTasks = _dataState.GetChangedSettingsData() != null ? [] : _dataState.GetWorkingTasks()!.Where(x =>
                x.Completed && x.DateCompleted != null && !x.CleanedUp && !IsExpired(x, userSettings.DeleteDelayDays)).ToList();
            foreach (var workingTask in completedTasks)
            {
                int daysPassedSinceTaskCompletion = (DateTime.UtcNow - (DateTime)workingTask.DateCompleted!).Days;
                int cleanupIntervalSetting = userSettings.CleanUpDelayDays;
                if (userSettings.CleanUpImmediately || (daysPassedSinceTaskCompletion > cleanupIntervalSetting))
                {
                    var date = workingTask.DateCompleted;
                    AdmitAutomaticTaskEdit(workingTask, nameof(TaskModel.CleanedUp), true,
                        row => row.Completed && row.DateCompleted == date);
                }
            }

            // remove TodayIndex from any completed (but not CleanedUp) tasks from view if completed > 1 day ago
            var oldCompletedTodayTasks = _dataState.GetWorkingTasks()!.Where(
                x => x.TodayIndex != null && x.Completed && (x.DateCompleted < DateTime.Now.Date)).ToList();
            foreach (TaskDisplayModel workingTask in oldCompletedTodayTasks)
            {
                var date = workingTask.DateCompleted;
                AdmitAutomaticTaskEdit(workingTask, nameof(TaskModel.TodayIndex), null,
                    row => row.Completed && row.DateCompleted == date);
            }
        }

        // deletes completed tasks kept longer than the delete delay, on the server and here. it runs during a sync, after
        // this device's changes are sent and other devices' are pulled, so it uses the saved delay. a task with a change
        // still waiting to be sent is left for a later sync, and each one is checked against the server's row, which a
        // change this sync just sent (such as reopening it) may have updated. nothing is queued: if a request fails, the
        // task is still on the server and the next sync tries again.
        async Task<DataSyncResult> IDataServiceInternal.DeleteExpiredTasks()
        {
            var session = _dataState.GetSession();
            DataSyncResult result = new();
            // a delay changed during this sync applies once it is saved
            if (_dataState.GetChangedSettingsData() != null) return result;

            int deleteDelayDays = _dataState.GetUserSettings()!.DeleteDelayDays;
            var expiredTasks = _dataState.GetTasks()!.Where(x => x.Id != null && IsExpired(x, deleteDelayDays) && QueuedChange(x) == null).ToList();
            foreach (var task in expiredTasks)
            {
                TaskModel? serverTask = await _taskEndpoint.GetTaskById(task.Id!.Value);
                session.Check();
                // a delay changed, or this task edited (such as reopened), while the earlier ones were deleted is sent first
                if (_dataState.GetChangedSettingsData() != null) break;
                if (QueuedChange(task) != null) continue;
                if (serverTask == null || !IsExpired(_mapper.Map<TaskDisplayModel>(serverTask), deleteDelayDays)) continue;

                // taken off this device, and the page, before the delete is sent, so it can't be edited while or after it
                // goes. if the delete fails and the task is still on the server, the next sync's pull brings it back and
                // that sync tries again.
                lock (session.Gate)
                {
                    session.Check();
                    if (QueuedChange(task) != null) continue;
                    EndRow(session, task);
                    _dataState.GetTasks()!.Remove(task);
                    _dataState.GetWorkingTasks()?.RemoveAll(x => x.Id == task.Id);
                }
                _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));

                using var saving = new SaveWrite(_dataState, session);
                saving.Start();
                await _taskEndpoint.DeleteTask(serverTask);
                session.Check();
                result.NumRowsDeleted++;
            }

            return result;
        }

        // manages today-view task time-sensitive auto deletion / cleanedUp status; for use prior to each sync
        void IDataServiceInternal.PerformTodayTaskCleanup()
        {
            var combinedTodayTasks = GetTodayTasks();

            // ensure any newly due/overdue tasks have a TodayIndex (a task whose change from before signing out is still waiting
            // is left until it is sent, as the change may complete it)
            int nextTodayIndex = NextIndex(combinedTodayTasks, x => x.TodayIndex);
            foreach (TaskDisplayModel task in combinedTodayTasks)
            {
                if (task.DueDate <= DateTime.Now.Date && task.TodayIndex == null)
                {
                    AdmitAutomaticTaskEdit(task, nameof(TaskModel.TodayIndex), nextTodayIndex, TodayEligible);
                    nextTodayIndex++;
                }
            }
        }

        public List<TaskDisplayModel> GetTodayTasks() => _dataHelper.GetTodayWorkingTasks();

        // data state CRUD operations
        // ====================

        // for front-end access to local data state
        public List<TaskDisplayModel>? GetDataStateTasks() => _dataState.GetWorkingTasks();

        // for populating local data state
        public async Task FetchRemoteTaskData()
        {
            var session = _dataState.GetSession();
            var taskList = await _taskEndpoint.GetAllTasksForUser();
            lock (session.Gate)
            {
                session.Check();
                var queue = _dataState.GetChangedTaskData();
                var displayTaskList = _mapper.Map<List<TaskDisplayModel>>(taskList);
                foreach (var old in _dataState.GetTasks()?.ToArray() ?? [])
                    if (old.Id == null)
                    {
                        if (IsLiveTaskDraft(old, queue)) displayTaskList.Add(old);
                    }
                    else if (!displayTaskList.Exists(task => task.Id == old.Id))
                        DataSyncService.EndMissingTask(_dataState, session, old.Id.Value, notify: false);
                displayTaskList.RemoveAll(task => task.Id.HasValue && queue.Exists(row => row.Id == task.Id && row.Deleted.HasValue));
                _dataState.SetTasks(displayTaskList);
                UpdateWorkingTasksFromDataState();
            }
            _dataState.PublishSave(session);
        }

        internal static bool IsLiveTaskDraft(TaskDisplayModel row, List<TaskDisplayModel> queue) =>
            row.Id == null && row.TempLocalId is int tempId && queue.Exists(queued =>
                queued.Id == null && queued.TempLocalId == tempId && !queued.Deleted.HasValue);

        // validates request, processes local add, flags for sync, refreshes UI
        public void AddTask(TaskDisplayModel workingTask)
        {
            var session = Session;
            if (session.Leaving) return;
            if (string.IsNullOrWhiteSpace(workingTask.TaskName)) { return; }

            AssignPicked(workingTask, project: true);
            AssignPicked(workingTask, project: false);
            if (workingTask.ProjectName == null || workingTask.ContextName == null)
            {
                workingTask.InboxIndex = NextIndex(_dataState.GetWorkingTasks()!, x => x.InboxIndex);
            }

            if (workingTask.Starred || _dataHelper.IsTaskDueOrOverDue(workingTask))
            {
                workingTask.TodayIndex = NextIndex(_dataState.GetWorkingTasks()!, x => x.TodayIndex);
            }

            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                // give temp local tracking id
                var currentTempId = _dataState.GetTempTaskId();
                workingTask.TempLocalId = _dataState.SetTempTaskId(++currentTempId);

                // flag for sync
                workingTask.ClientLastUpdated = DateTimeOffset.Now;
                var queued = workingTask.Clone();
                _dataState.GetChangedTaskData().Add(queued);
                session.Restamp(queued);

                // update local data state
                _dataState.GetWorkingTasks()!.Add(workingTask.Clone());
                _dataState.GetTasks()!.Add(workingTask.Clone());
            }

            _dataState.PublishSave(session);
            // trigger UI update
            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
        }

        // validates request, processes local delete, flags for sync, refreshes UI
        public void DeleteTask(TaskDisplayModel workingTask)
        {
            var session = Session;
            if (session.Leaving) return;
            bool publishSave = true;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                var id = workingTask.Id;
                // update local data state
                if (id == null) // never existed on server; insert was pending push
                {
                    EndRow(session, workingTask);
                    // local delete
                    var dataStateTask = _dataState.GetTasks()!.Find(x => x.TempLocalId == workingTask.TempLocalId);
                    if (dataStateTask != null) _dataState.GetTasks()!.Remove(dataStateTask);
                    var changedTask = _dataState.GetChangedTaskData().Find(x => x.TempLocalId == workingTask.TempLocalId);
                    if (changedTask != null)
                    {
                        if (ReferenceEquals(session.Creating, changedTask) || session.Creates.ContainsKey(changedTask))
                        {
                            changedTask.Deleted = DateTimeOffset.Now;
                            changedTask.ClientLastUpdated = changedTask.Deleted.Value;
                            session.Restamp(changedTask);
                        }
                        else
                        {
                            _dataState.GetChangedTaskData().Remove(changedTask);
                            session.WriteRevision++;
                        }
                    }
                    _dataState.GetWorkingTasks()!.Remove(workingTask);
                }
                else if (_dataState.GetTasks()?.Find(row => row.Id == id) is not { } dataStateTask)
                {
                    if (_dataState.GetWorkingTasks()?.RemoveAll(row => row.Id == id) is not > 0) return;
                    publishSave = false;
                }
                else
                {
                    EndRow(session, workingTask);
                    // flag for server delete on sync
                    dataStateTask.Deleted = DateTimeOffset.Now;
                    dataStateTask.ClientLastUpdated = DateTimeOffset.Now;

                    // if had an update pending push, turn it into the delete instead of adding a duplicate to changedTaskData
                    // only mark it: a push may already be sending its values
                    var queuedTask = _dataState.GetChangedTaskData().Find(x => x.Id == dataStateTask.Id);
                    if (queuedTask == null) _dataState.GetChangedTaskData().Add(queuedTask = dataStateTask.Clone());
                    else (queuedTask.Deleted, queuedTask.ProjectId, queuedTask.ContextId) =
                        (dataStateTask.Deleted, dataStateTask.ProjectId, dataStateTask.ContextId);
                    session.Restamp(queuedTask);

                    // local delete
                    _dataState.GetTasks()!.Remove(dataStateTask);
                    _dataState.GetWorkingTasks()!.Remove(workingTask);
                }
            }

            if (publishSave) _dataState.PublishSave(session);
            // trigger UI update
            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
        }

        public void UpdateTaskData(TaskDisplayModel workingTask)
        {
            var session = Session;
            lock (session.Gate)
                foreach (var change in ScalarChange.CarriedBy(workingTask).OrderBy(change => change.Order))
                    if (!session.HasCapture(change))
                        AdmitEdit(CaptureEdit(session, workingTask, change));
            _dataState.PublishSave(session);
        }
    }
}
