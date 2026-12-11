using AutoMapper;
using System;
using System.Collections.Generic;
using System.Linq;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Utilities
{
    public struct TaskDataCompareResult
    {
        public bool HasChanged;
        public bool ProjectNameChanged;
        public bool ContextNameChanged;
        public bool IndicesOnly;
    }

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

        public TaskDataCompareResult HasTaskDataChanged(TaskDisplayModel displayTask)
        {
            TaskModel compareAgainstTask;

            if (displayTask.Id == null && displayTask.TempLocalId != null)
            {
                TaskDisplayModel unpushedTask = _dataState.GetChangedTaskData().Find(
                    x => x.TempLocalId == displayTask.TempLocalId)!;
                compareAgainstTask = _mapper.Map<TaskModel>(unpushedTask);
            }
            else
            {
                TaskDisplayModel dataStateTask = _dataState.GetTasks()!.Find(
                    x => x.Id == displayTask.Id)!;
                compareAgainstTask = _mapper.Map<TaskModel>(dataStateTask);
            }

            static bool AreUserEditablePropertiesEqual(TaskModel taskA, TaskModel taskB)
            {
                return AreNonIndexPropertiesEqual(taskA, taskB) && AreIndexPropertiesEqual(taskA, taskB);
            }

            static bool AreNonIndexPropertiesEqual(TaskModel taskA, TaskModel taskB)
            {
                return taskA.TaskName == taskB.TaskName &&
                       taskA.Completed == taskB.Completed &&
                       taskA.ProjectName == taskB.ProjectName &&
                       taskA.ContextName == taskB.ContextName &&
                       taskA.DueDate == taskB.DueDate &&
                       taskA.Starred == taskB.Starred &&
                       taskA.CleanedUp == taskB.CleanedUp;
            }

            static bool AreIndexPropertiesEqual(TaskModel taskA, TaskModel taskB)
            {
                return taskA.InboxIndex == taskB.InboxIndex &&
                       taskA.ProjectIndex == taskB.ProjectIndex &&
                       taskA.ContextIndex == taskB.ContextIndex &&
                       taskA.TodayIndex == taskB.TodayIndex;
            }

            TaskModel task = _mapper.Map<TaskModel>(displayTask);
            bool hasChanged = !AreUserEditablePropertiesEqual(task, compareAgainstTask);

            return new()
            {
                HasChanged = hasChanged,
                ProjectNameChanged = displayTask.ProjectName != compareAgainstTask.ProjectName,
                ContextNameChanged = displayTask.ContextName != compareAgainstTask.ContextName,
                IndicesOnly = AreNonIndexPropertiesEqual(task, compareAgainstTask) && hasChanged
            };
        }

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
