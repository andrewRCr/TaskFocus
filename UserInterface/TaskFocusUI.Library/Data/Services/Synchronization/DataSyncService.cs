using AutoMapper;
using Microsoft.Extensions.Logging;
using System;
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
    // one full sync, from start to finish; each other part of this class is named for its job
    public partial class DataSyncService : ServiceBase, IDataSyncService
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
            session.FoundMovedTask = false;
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
    }
}
