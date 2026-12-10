using System;
using System.Collections.Generic;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.State
{
    internal static class IDataStateExtensions
    {
        public static UserDisplayModel? GetCurrentUser(this IDataState iface) => ((IDataStateInternal)iface).CurrentUser;

        public static void SetCurrentUser(this IDataState iface, 
                                          UserDisplayModel? user) => ((IDataStateInternal)iface).CurrentUser = user;

        public static UserDisplayModel? GetWorkingCurrentUser(this IDataState iface) => ((IDataStateInternal)iface).WorkingCurrentUser;

        internal static void SetWorkingCurrentUser(this IDataState state, UserDisplayModel? value, bool notify) =>
            ((IDataStateInternal)state).SetWorkingCurrentUser(value, notify);

        internal static void SetWorkingUserSettings(this IDataState state, UserSettingsDisplayModel? value, bool notify) =>
            ((IDataStateInternal)state).SetWorkingUserSettings(value, notify);

        public static void SetWorkingCurrentUser(this IDataState iface,
                                          UserDisplayModel? workingUser) => ((IDataStateInternal)iface).WorkingCurrentUser = workingUser;

        public static UserSettingsDisplayModel? GetUserSettings(this IDataState iface) => ((IDataStateInternal)iface).UserSettings;

        public static void SetUserSettings(this IDataState iface,
                                           UserSettingsDisplayModel? userSettings) => ((IDataStateInternal)iface).UserSettings = userSettings;

        public static UserSettingsDisplayModel? GetWorkingUserSettings(this IDataState iface) => ((IDataStateInternal)iface).WorkingUserSettings;

        public static void SetWorkingUserSettings(this IDataState iface,
                                           UserSettingsDisplayModel? workingUserSettings) => ((IDataStateInternal)iface).WorkingUserSettings = workingUserSettings;

        public static List<TaskDisplayModel>? GetTasks(this IDataState iface) => ((IDataStateInternal)iface).Tasks;

        public static void SetTasks(this IDataState iface,
                                    List<TaskDisplayModel>? tasks) => ((IDataStateInternal)iface).Tasks = tasks;

        public static List<TaskDisplayModel>? GetWorkingTasks(this IDataState iface) => ((IDataStateInternal)iface).WorkingTasks;

        public static void SetWorkingTasks(this IDataState iface,
                                           List<TaskDisplayModel>? tasks) => ((IDataStateInternal)iface).WorkingTasks = tasks;

        public static List<ProjectDisplayModel>? GetProjects(this IDataState iface) => ((IDataStateInternal)iface).Projects;

        public static void SetProjects(this IDataState iface,
                                       List<ProjectDisplayModel>? projects) => ((IDataStateInternal)iface).Projects = projects;

        public static List<ProjectDisplayModel>? GetWorkingProjects(this IDataState iface) => ((IDataStateInternal)iface).WorkingProjects;

        public static void SetWorkingProjects(this IDataState iface,
                                              List<ProjectDisplayModel>? projects) => ((IDataStateInternal)iface).WorkingProjects = projects;

        public static List<ContextDisplayModel>? GetContexts(this IDataState iface) => ((IDataStateInternal)iface).Contexts;

        public static void SetContexts(this IDataState iface,
                                              List<ContextDisplayModel>? contexts) => ((IDataStateInternal)iface).Contexts = contexts;

        public static List<ContextDisplayModel>? GetWorkingContexts(this IDataState iface) => ((IDataStateInternal)iface).WorkingContexts;

        public static void SetWorkingContexts(this IDataState iface,
                                              List<ContextDisplayModel>? contexts) => ((IDataStateInternal)iface).WorkingContexts = contexts;

        public static ESyncStatus GetCurrentSyncStatus(this IDataState iface) => ((IDataStateInternal)iface).CurrentSyncStatus;

        public static void SetCurrentSyncStatus(this IDataState iface,
                                          ESyncStatus status) => ((IDataStateInternal)iface).CurrentSyncStatus = status;

        public static int GetSyncIntervalSeconds(this IDataState iface) => ((IDataStateInternal)iface).SyncInterval;

        public static void SetSyncIntervalSeconds(this IDataState iface,
                                          int intervalSeconds) => ((IDataStateInternal)iface).SyncInterval = intervalSeconds;

        public static DateTimeOffset GetLastSync(this IDataState iface) => ((IDataStateInternal)iface).LastSync;

        public static void SetLastSync(this IDataState iface,
                                          DateTimeOffset time) => ((IDataStateInternal)iface).LastSync = time;

        public static DataSyncResult GetLastSyncResult(this IDataState iface) => ((IDataStateInternal)iface).LastSyncResult;

        public static void SetLastSyncResult(this IDataState iface,
                                          DataSyncResult result) => ((IDataStateInternal)iface).LastSyncResult = result;

        internal static ClientSession GetSession(this IDataState state) => ((IDataStateInternal)state).Session;

        internal static void EndSession(this IDataState state)
        {
            var data = (IDataStateInternal)state;
            var ended = data.Session;
            ended.End();
            data.Session = new ClientSession();
        }


        public static UserDisplayModel? GetChangedUserData(this IDataState iface) => ((IDataStateInternal)iface).ChangedUserData;

        public static void SetChangedUserData(this IDataState iface,
                                          UserDisplayModel? changedUser) => ((IDataStateInternal)iface).ChangedUserData = changedUser;

        public static UserSettingsDisplayModel? GetChangedSettingsData(this IDataState iface) => ((IDataStateInternal)iface).ChangedUserSettingsData;

        public static void SetChangedSettingsData(this IDataState iface,
                                          UserSettingsDisplayModel? changedSettings) => ((IDataStateInternal)iface).ChangedUserSettingsData = changedSettings;

        public static List<TaskDisplayModel> GetChangedTaskData(this IDataState iface) => ((IDataStateInternal)iface).ChangedTaskData;

        public static void SetChangedTaskData(this IDataState iface,
                                          List<TaskDisplayModel> changedTasks) => ((IDataStateInternal)iface).ChangedTaskData = changedTasks;

        public static List<ProjectDisplayModel> GetChangedProjectData(this IDataState iface) => ((IDataStateInternal)iface).ChangedProjectData;

        public static void SetChangedProjectData(this IDataState iface,
                                          List<ProjectDisplayModel> changedProjects) => ((IDataStateInternal)iface).ChangedProjectData = changedProjects;

        public static List<ContextDisplayModel> GetChangedContextData(this IDataState iface) => ((IDataStateInternal)iface).ChangedContextData;

        public static void SetChangedContextData(this IDataState iface,
                                          List<ContextDisplayModel> changedContexts) => ((IDataStateInternal)iface).ChangedContextData = changedContexts;

        public static int GetTempTaskId(this IDataState iface) => ((IDataStateInternal)iface).TempTaskId;

        public static int SetTempTaskId(this IDataState iface,
                                          int newValue) => ((IDataStateInternal)iface).TempTaskId = newValue;

        public static int GetTempProjectId(this IDataState iface) => ((IDataStateInternal)iface).TempProjectId;

        public static int SetTempProjectId(this IDataState iface,
                                          int newValue) => ((IDataStateInternal)iface).TempProjectId = newValue;

        public static int GetTempContextId(this IDataState iface) => ((IDataStateInternal)iface).TempContextId;

        public static int SetTempContextId(this IDataState iface,
                                          int newValue) => ((IDataStateInternal)iface).TempContextId = newValue;

        public static bool IsDataLoaded(this IDataState iface) => ((IDataStateInternal)iface).IsDataLoaded();       
    }
}
