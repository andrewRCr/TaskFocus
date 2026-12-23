namespace TaskFocusUI.Library.Data.Services.Access
{
    internal static class IDataServiceExtensions
    {
        internal static void UpdateAllWorkingDataAfterPull(this IDataService iface, bool force) =>
            ((IDataServiceInternal)iface).UpdateAllWorkingDataAfterPull(force);

        public static void PerformCompletedTaskCleanup(this IDataService iface) => 
            ((IDataServiceInternal)iface).PerformCompletedTaskCleanup();

        public static System.Threading.Tasks.Task<TaskFocusUI.Library.Data.Utilities.DataSyncResult> DeleteExpiredTasks(this IDataService iface) =>
            ((IDataServiceInternal)iface).DeleteExpiredTasks();

        public static void PerformTodayTaskCleanup(this IDataService iface) =>
            ((IDataServiceInternal)iface).PerformTodayTaskCleanup();
    }
}
