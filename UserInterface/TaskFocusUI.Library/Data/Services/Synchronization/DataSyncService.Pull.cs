using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // fetching everything, and fitting it to what is still waiting
    public partial class DataSyncService
    {
        // PULLSYNC(): gets all records and updates local client data with any changes (inserts, deletions, updates)
        // what changed is told from the copy held here, never from a clock: each device stamps its changes with its own
        private async Task<DataSyncResult> PullSync(ClientSession session, Func<bool> interrupted)
        {
            DataSyncResult pullResult = new();

            // user data
            if (interrupted()) return pullResult;
            UserModel serverUser = await _userEndpoint.GetCurrentUserData();
            session.Check();
            // a changed address leaves the row's stamps as they were
            if (!SyncRowComparison.SameStamps(serverUser, _dataState.GetCurrentUser()!) || serverUser.Email != _dataState.GetCurrentUser()!.Email)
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
            if (!SyncRowComparison.SameStamps(serverSettings, _dataState.GetUserSettings()!)) // remote changes have occurred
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
                foreach (var row in _mapper.Map<List<TaskDisplayModel>>(serverTasks))
                {
                    if (queue.Exists(task => task.Id == row.Id && task.Deleted.HasValue)) continue;
                    saved.Add(row);
                    if (!previous.TryGetValue(row.Id!.Value, out var prior)) pullResult.NumRowsInserted++;
                    else if (!SyncRowComparison.SameValues(prior, row)) pullResult.NumRowsUpdated++;
                }
            }

            _dataState.PublishSave(session);

            // project data
            DataSyncResult projectsPullResult = new();
            bool projectsChanged = false;
            if (interrupted()) return pullResult;
            List<ProjectModel> serverProjects = await _projectEndpoint.GetAllProjectsForUser();
            session.Check();

            // handle local deletions (originating from another client)
            projectsPullResult.NumRowsDeleted = RemoveMissingCollections(session, serverProjects.ConvertAll(x => x.Id),
                _dataState.GetProjects()!, _dataState.GetChangedProjectData(), _dataState.GetWorkingProjects()!);

            // handle local inserts/updates (originating from another client)
            foreach (var serverProject in serverProjects)
            {
                DataSyncResult serverProjectResult = PullSyncableData(session, _mapper.Map<ProjectDisplayModel>(serverProject), ref projectsChanged);
                projectsPullResult = _dataHelper.CombineSyncResults(projectsPullResult, serverProjectResult);
            }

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

            // handle local deletions (originating from another client)
            contextsPullResult.NumRowsDeleted = RemoveMissingCollections(session, serverContexts.ConvertAll(x => x.Id),
                _dataState.GetContexts()!, _dataState.GetChangedContextData(), _dataState.GetWorkingContexts()!);

            // handle local inserts/updates (originating from another client)
            foreach (var serverContext in serverContexts)
            {
                DataSyncResult serverContextResult = PullSyncableData(session, _mapper.Map<ContextDisplayModel>(serverContext), ref contextsChanged);
                contextsPullResult = _dataHelper.CombineSyncResults(contextsPullResult, serverContextResult);
            }

            if (contextsChanged || contextsPullResult.NumRowsDeleted > 0)
                _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Contexts));
            if (_dataHelper.SyncChangesDetected(contextsPullResult))
                pullResult = _dataHelper.CombineSyncResults(pullResult, contextsPullResult);

            // finalize, return result
            if (!_dataHelper.SyncChangesDetected(pullResult)) LogInformation("No changes detected on pull.");
            LogInformation("Pull complete.");
            return pullResult;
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
                return new() { NumRowsUpdated = updated ? 1 : 0 };
            }
        }

        private static bool IsLiveCreate(ISyncableData queued, int tempId) =>
            queued.Id == null && queued.TempLocalId == tempId && !queued.Deleted.HasValue;

        // removes rows deleted on another device, and drafts whose create is no longer queued. the rest keep their places:
        // the server's order follows with its rows, and a draft is already last
        private int RemoveMissingCollections<T>(ClientSession session, List<int?> serverIds, List<T> saved, List<T> queue, List<T> working)
            where T : class, ICollectionDisplayModel
        {
            var missing = saved.FindAll(row => row.Id.HasValue
                ? !serverIds.Contains(row.Id)
                : !queue.Exists(edit => row.TempLocalId is int tempId && IsLiveCreate(edit, tempId)));
            foreach (var row in missing)
            {
                if (row.Id is int id) EndMissingCollection(session, id, queue, saved, working);
                else saved.Remove(row);
            }
            return missing.Count;
        }
    }
}
