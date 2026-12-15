using AutoMapper;
using System;
using System.Collections.Generic;
using System.Linq;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Utilities
{
    public struct DataSyncResult
    {
        public int NumRowsInserted = 0;
        public int NumRowsDeleted = 0;
        public int NumRowsUpdated = 0;

        public DataSyncResult() {}
    }

    public partial class DataHelper : IDataHelper
    {
        public DataHelper(IMapper mapper, IDataState dataState)
        {
            _mapper = mapper;
            _dataState = dataState;
        }

        private IMapper _mapper;
        private IDataState _dataState;

        // tracking front-end data focus
        // note: on interface (IDataHelper), these setters are internal (i.e., front-end read-only)
        public ProjectDisplayModel? FocusedProject { get; set; }
        public List<TaskDisplayModel>? FocusedProjectTasks { get; set; }
        public ContextDisplayModel? FocusedContext { get; set; }
        public List<TaskDisplayModel>? FocusedContextTasks { get; set; }

        // task helpers
        // ====================

        public bool IsTaskDueOrOverDue(TaskDisplayModel frontEndTask)
        {
            if (frontEndTask.DueDate != null)
            {
                return frontEndTask.DueDate <= DateTime.Now.Date;
            }

            return false;
        }

        public List<TaskDisplayModel> GetTodayWorkingTasks()
        {
            List<TaskDisplayModel> dueTasks = _dataState.GetWorkingTasks()!.Where(x =>
                (x.DueDate <= DateTime.Now.Date) && !x.CleanedUp &&
                (x.DateCompleted == null || x.DateCompleted == DateTime.Now.Date)).ToList();
            List<TaskDisplayModel> starredTasks = _dataState.GetWorkingTasks()!.Where(x =>
                (x.Starred == true) && !x.CleanedUp &&
                (x.DateCompleted == null || x.DateCompleted == DateTime.Now.Date)).ToList();
            List<TaskDisplayModel> combinedTodayTasks = dueTasks.Union(starredTasks).ToList();

            return combinedTodayTasks;
        }

        // project helpers
        // ====================

        public bool IsNewProjectNameUnique(string name) => IsUpdatedProjectNameUnique(new() { ProjectName = name });

        public bool IsUpdatedProjectNameUnique(ProjectDisplayModel item) =>
            !_dataState.GetProjects()!.Any(row => (item.Id.HasValue ? row.Id != item.Id :
                !item.TempLocalId.HasValue || row.Id.HasValue || row.TempLocalId != item.TempLocalId) &&
                string.Equals(row.ProjectName.Trim(), item.ProjectName.Trim(), StringComparison.CurrentCultureIgnoreCase));

        // context helpers
        // ====================

        public bool IsNewContextNameUnique(string name) => IsUpdatedContextNameUnique(new() { ContextName = name });

        public bool IsUpdatedContextNameUnique(ContextDisplayModel item) =>
            !_dataState.GetContexts()!.Any(row => (item.Id.HasValue ? row.Id != item.Id :
                !item.TempLocalId.HasValue || row.Id.HasValue || row.TempLocalId != item.TempLocalId) &&
                string.Equals(row.ContextName.Trim(), item.ContextName.Trim(), StringComparison.CurrentCultureIgnoreCase));

        // user data helpers
        // ====================

        public bool HasSettingsDataChanged(UserSettingsDisplayModel workingSettings)
        {
            static bool AreUserEditablePropertiesEqual(UserSettingsDisplayModel settingsA, UserSettingsDisplayModel settingsB)
            {
                return settingsA.CleanUpImmediately == settingsB.CleanUpImmediately &&
                       settingsA.CleanUpDelayDays == settingsB.CleanUpDelayDays &&
                       settingsA.DeleteDelayDays == settingsB.DeleteDelayDays;
            }

            return !AreUserEditablePropertiesEqual(workingSettings, _dataState.GetUserSettings()!);
        }

        public bool HasUserDataChanged(UserDisplayModel workingUser)
        {
            static bool AreUserEditablePropertiesEqual(UserDisplayModel userDataA, UserDisplayModel userDataB)
            {
                return userDataA.FirstName == userDataB.FirstName &&
                       userDataA.LastName == userDataB.LastName;
            }

            return !AreUserEditablePropertiesEqual(workingUser, _dataState.GetCurrentUser()!);
        }

        // synchronization helpers
        // ====================

        public DataSyncResult CombineSyncResults(DataSyncResult resultA, DataSyncResult resultB)
        {
            DataSyncResult combinedResult;
            combinedResult.NumRowsInserted = resultA.NumRowsInserted + resultB.NumRowsInserted;
            combinedResult.NumRowsDeleted = resultA.NumRowsDeleted + resultB.NumRowsDeleted;
            combinedResult.NumRowsUpdated = resultA.NumRowsUpdated + resultB.NumRowsUpdated;

            return combinedResult;
        }

        public bool SyncChangesDetected(DataSyncResult result)
        {
            return result.NumRowsInserted != 0 || result.NumRowsDeleted != 0 || result.NumRowsUpdated != 0;
        }
    }
}
