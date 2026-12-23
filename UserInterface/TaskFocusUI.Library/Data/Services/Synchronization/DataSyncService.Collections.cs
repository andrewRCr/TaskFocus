using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // sending projects and contexts
    public partial class DataSyncService
    {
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
    }
}
