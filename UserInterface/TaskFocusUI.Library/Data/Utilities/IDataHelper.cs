using System.Collections.Generic;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Utilities
{
    public interface IDataHelper
    {
        bool IsTaskDueOrOverDue(TaskDisplayModel workingTask);
        List<TaskDisplayModel> GetTodayWorkingTasks();

        bool IsNewProjectNameUnique(string proposedProjectName);
        bool IsUpdatedProjectNameUnique(ProjectDisplayModel updatedDisplayProject);

        bool IsNewContextNameUnique(string proposedContextName);
        bool IsUpdatedContextNameUnique(ContextDisplayModel updatedDisplayContext);

        bool HasSettingsDataChanged(UserSettingsDisplayModel workingSettings);
        bool HasUserDataChanged(UserDisplayModel workingUser);

        DataSyncResult CombineSyncResults(DataSyncResult resultA, DataSyncResult resultB);
        bool SyncChangesDetected(DataSyncResult result);
    }
}