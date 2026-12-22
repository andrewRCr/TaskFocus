using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService
    {
        private List<TaskDisplayModel> ContextTasks(int? id, string name) =>
            _dataState.GetWorkingTasks()!.Where(task => IsAssignedToCollection(task.ContextId, task.ContextName, id, name)).ToList();

        // updates local "working" copy of context data, for use after sync
        private void UpdateWorkingContextsFromDataState()
        {
            List<ContextDisplayModel> workingContextList = _dataState.GetContexts()!.ConvertAll(context => context.Clone());
            _dataState.SetWorkingContexts(workingContextList);
        }

        // data state CRUD operations
        // ====================

        // for front-end access to data state
        public List<ContextDisplayModel>? GetDataStateContexts() => _dataState.GetWorkingContexts();

        // for populating local data state
        public async Task FetchRemoteContextData()
        {
            var session = _dataState.GetSession();
            var contextList = await _contextEndpoint.GetAllContextsForUser();
            session.Check();
            contextList.Sort((a, b) => Nullable.Compare(a.OrderIndex, b.OrderIndex));

            var displayContextList = _mapper.Map<List<ContextDisplayModel>>(contextList);
            lock (session.Gate)
                ReplaceCollections(session, displayContextList, _dataState.GetChangedContextData(), row => row.Clone(), rows => _dataState.SetContexts(rows));
            UpdateWorkingContextsFromDataState();

            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Contexts));
        }

        public async Task FetchRemoteContextAndTasksById(int id)
        {
            var session = _dataState.GetSession();
            var context = await _contextEndpoint.GetContextById(id);
            session.Check();
            var displayContext = _mapper.Map<ContextDisplayModel>(context);
            _dataHelper.FocusedContext = displayContext;

            var contextTasks = await _taskEndpoint.GetAllContextTasksById(id);
            session.Check();
            var displayContextTasks = _mapper.Map<List<TaskDisplayModel>>(contextTasks);
            _dataHelper.FocusedContextTasks = displayContextTasks;
        }

        // validates request, processes local add, flags for sync, refreshes UI
        public ContextDisplayModel? AddContext(ContextModel newContext)
        {
            var session = Session;
            if (session.Leaving) return null;
            if (CollectionNames.IsInvalid(newContext.ContextName, false)) return null;

            if (!_dataHelper.IsNewContextNameUnique(newContext.ContextName))
            {
                LogError("Unable to create context: context names must be unique.");
                return null;
            }

            newContext.ContextName = CollectionNames.ForCreate(newContext.ContextName, false);
            // map to display model
            ContextDisplayModel newDisplayContext = _mapper.Map<ContextDisplayModel>(newContext);
            // determine OrderIndex for context
            newDisplayContext.OrderIndex = _dataState.GetContexts()!.Max(x => x.OrderIndex) + 1 ?? 0;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return null;
                // give temp local tracking id
                var currentTempId = _dataState.GetTempContextId();
                newDisplayContext.TempLocalId = _dataState.SetTempContextId(++currentTempId);

                // flag for sync
                newDisplayContext.ClientLastUpdated = DateTimeOffset.Now;
                var queued = newDisplayContext.Clone();
                _dataState.GetChangedContextData().Add(queued);
                session.Restamp(queued);

                // update local data state
                _dataState.GetWorkingContexts()!.Add(newDisplayContext.Clone());
                _dataState.GetContexts()!.Add(newDisplayContext.Clone());
            }

            _dataState.PublishSave(session);
            // trigger UI update + request sync
            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Contexts));
            InvokeSyncRequest(nameof(AddContext));

            return newDisplayContext;
        }

        // validates request, processes local deletion, flags for sync, refreshes UI
        public void DeleteContext(ContextDisplayModel workingContext)
        {
            var session = Session;
            if (session.Leaving) return;
            // map from ContextDisplayModel to ContextModel
            ContextModel context = _mapper.Map<ContextModel>(workingContext);

            foreach (var task in ContextTasks(context.Id, context.ContextName))
            {
                task.ContextName = null;
                UpdateTaskData(task);
            }

            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                EndRow(session, workingContext);
                // update local data state
                if (context.Id == null) // never existed on server; insert was pending push
                {
                    // local delete
                    var dataStateContext = _dataState.GetContexts()!.Find(x => x.TempLocalId == workingContext.TempLocalId);
                    if (dataStateContext != null) _dataState.GetContexts()!.Remove(dataStateContext);
                    var changedContext = _dataState.GetChangedContextData().Find(x => x.TempLocalId == workingContext.TempLocalId);
                    if (changedContext != null)
                    {
                        // keep the entry for any active push and release its pending name and temporary ID
                        changedContext.Deleted = DateTimeOffset.Now;
                        changedContext.ClientLastUpdated = changedContext.Deleted.Value;
                        session.Restamp(changedContext);
                        changedContext.TempLocalId = null;
                    }
                    _dataState.GetWorkingContexts()!.Remove(workingContext);
                }
                else
                {
                    var dataStateContext = _dataState.GetContexts()!.Find(x => x.Id == context.Id)!;
                    // flag for server delete on sync
                    dataStateContext.Deleted = DateTimeOffset.Now;
                    dataStateContext.ClientLastUpdated = DateTimeOffset.Now;

                    var queuedContext = _dataState.GetChangedContextData().Find(x => x.Id == dataStateContext.Id);
                    if (queuedContext == null) _dataState.GetChangedContextData().Add(queuedContext = dataStateContext.Clone());
                    else queuedContext.Deleted = dataStateContext.Deleted;
                    session.Restamp(queuedContext);

                    // local delete
                    if (dataStateContext != null) _dataState.GetContexts()!.Remove(dataStateContext);
                    _dataState.GetWorkingContexts()!.Remove(workingContext);
                }
                foreach (var row in _dataState.GetWorkingContexts()!.Where(row => row.OrderIndex > workingContext.OrderIndex))
                    RecordCollectionPosition(session, row, row.OrderIndex!.Value - 1);
            }

            _dataState.PublishSave(session);
            // trigger UI update
            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Contexts));
        }

    }
}
