using AutoMapper;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService : ServiceBase, IDataService, IDataServiceInternal
    {
        public DataService(IMapper mapper,
                           IDataHelper dataHelper,
                           IDataState dataState,
                           IUserEndpoint userEndpoint,
                           ITaskEndpoint taskEndpoint,
                           IProjectEndpoint projectEndpoint,
                           IContextEndpoint contextEndpoint,
                           ILogger<DataService> logger) : base(mapper, dataHelper, dataState, userEndpoint, taskEndpoint, projectEndpoint, contextEndpoint)
        {

            _mapper = mapper;
            _dataHelper = dataHelper;
            _dataState = dataState ?? new DataState();
            _userEndpoint = userEndpoint;
            _taskEndpoint = taskEndpoint;
            _projectEndpoint = projectEndpoint;
            _contextEndpoint = contextEndpoint;

            _logger = logger;
        }

        // helper methods
        // ====================

        // makes working copy clones of new data state
        void IDataServiceInternal.UpdateAllWorkingDataAfterPull(bool force)
        {
            if (!UpdateWorkingTasksFromDataState(force)) return;
            UpdateWorkingProjectsFromDataState();
            UpdateWorkingContextsFromDataState();
        }

        // for use when removing a project/context
        void IDataServiceInternal.ShiftCollectionOrderIndices<T>(T collectionDisplayModel, List<T> collectionSource)
        {
            int? previouslyAssignedCollectionIndex = collectionDisplayModel.OrderIndex;

            foreach (T item in collectionSource)
            {
                bool shiftNeeded = item.OrderIndex > previouslyAssignedCollectionIndex;
                if (shiftNeeded) { item.OrderIndex--; }
            }
        }

        // for handling manual sync request events
        public event EventHandler<string>? SyncRequestHandler;

        private ClientSession Session => _dataState.GetSession();

        public CancellationToken SessionToken => Session.Token;
        public bool CanEdit => !Session.Leaving;

        public void InvokeSyncRequest(string sourceName)
        {
            if (CanEdit) SyncRequestHandler?.Invoke(this, sourceName);
        }

        public bool IsDataStateLoaded() => _dataState.IsDataLoaded();

        public DateTimeOffset GetDataStateLastSync() => _dataState.GetLastSync();

        public DataSyncResult GetDataStateLastSyncResult() => _dataState.GetLastSyncResult();

        public ESyncStatus GetCurrentSyncStatus() => _dataState.GetCurrentSyncStatus();

        public int GetSyncIntervalSeconds() => _dataState.GetSyncIntervalSeconds();

        public void ResetDataStateOnLogout()
        {
            _dataState.EndSession();
            _dataState.GetChangedTaskData().Clear();
            _dataState.GetChangedProjectData().Clear();
            _dataState.GetChangedContextData().Clear();
            _dataState.SetChangedUserData(null);
            _dataState.SetChangedSettingsData(null);
            ((IDataStateInternal)_dataState).SaveSnapshotChanged?.Invoke();
            _dataState.SetTempContextId(0);
            _dataHelper.FocusedProject = null;
            _dataHelper.FocusedProjectTasks = null;
            _dataHelper.FocusedContext = null;
            _dataHelper.FocusedContextTasks = null;
            _dataState.SetLastSyncResult(new DataSyncResult());
            _dataState.SetCurrentSyncStatus(ESyncStatus.Initializing);
            _dataState.SetCurrentUser(null);
            _dataState.SetWorkingCurrentUser(null);
            _dataState.SetUserSettings(null);
            _dataState.SetWorkingUserSettings(null);
            _dataState.SetTasks(null);
            _dataState.SetWorkingTasks(null);
            _dataState.SetProjects(null);
            _dataState.SetWorkingProjects(null);
            _dataState.SetContexts(null);
            _dataState.SetWorkingContexts(null);
            _dataState.SetLastSync(DateTimeOffset.MinValue);
        }

        // data state CRUD operations
        // ====================

        // for populating local data state
        public async Task FetchAllRemoteData()
        {
            var session = _dataState.GetSession();
            try
            {
                await FetchRemoteUserData();
                session.Check();
                await FetchRemoteSettingsData();
                session.Check();
                await FetchRemoteTaskData();
                session.Check();
                await FetchRemoteProjectData();
                session.Check();
                await FetchRemoteContextData();
                session.Check();
                LogInformation("FetchAllRemoteData call processed successfully.");

            }
            catch (Exception ex)
            {
                if (!session.Token.IsCancellationRequested) LogError(ex.Message);
                throw;
            }
        }
    }
}
