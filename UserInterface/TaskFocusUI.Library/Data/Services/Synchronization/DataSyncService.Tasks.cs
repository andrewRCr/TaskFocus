using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // sending tasks
    public partial class DataSyncService
    {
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
                        if (id != null && !waitingForProject && !waitingForContext)
                        {
                            if (_dataState.GetWorkingTasks()!.Find(row => row.Id == id) is { } shown &&
                                (shown.ProjectId, shown.ContextId) != (body.ProjectId, body.ContextId)) session.FoundMovedTask = true;
                            // the edits' Inbox place was worked out for the parents this device knew, and the row can have others
                            if ((body.ProjectId, body.ContextId, body.CleanedUp) != (basis.ProjectId, basis.ContextId, basis.CleanedUp) ||
                                write.Fields!.Any(field => field.Field == nameof(body.InboxIndex)))
                            {
                                if (body.CleanedUp || body.ProjectId != null && body.ContextId != null) body.InboxIndex = null;
                                else body.InboxIndex ??= DataService.NextIndex(_dataState.GetWorkingTasks()!.Concat(_dataState.GetTasks()!)
                                    .Where(row => row.Id != id), row => row.InboxIndex);
                            }
                        }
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
    }
}
