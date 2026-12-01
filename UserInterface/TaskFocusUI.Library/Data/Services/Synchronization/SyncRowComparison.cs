using System;
using System.Collections.Generic;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    internal static class SyncRowComparison
    {
        public static bool SameRows<T>(List<T> saved, List<T> working, Func<T, T, bool> sameValues) where T : ISyncableData
        {
            if (saved.Count != working.Count) return false;

            var byKey = new Dictionary<(int? Id, int? TempLocalId), T>(saved.Count);
            foreach (var row in saved)
            {
                var key = Key(row);
                if (key == (null, null) || !byKey.TryAdd(key, row)) return false;
            }

            foreach (var row in working)
            {
                if (!byKey.Remove(Key(row), out var savedRow) || !sameValues(savedRow, row)) return false;
            }

            return true;
        }

        private static (int? Id, int? TempLocalId) Key(ISyncableData row) =>
            (row.Id, row.Id.HasValue ? null : row.TempLocalId);

        public static bool SameValues(TaskDisplayModel left, TaskDisplayModel right) =>
            SameSyncValues(left, right) &&
            left.UserId == right.UserId &&
            left.TaskName == right.TaskName &&
            left.ProjectId == right.ProjectId &&
            left.ProjectName == right.ProjectName &&
            left.ContextId == right.ContextId &&
            left.ContextName == right.ContextName &&
            left.DueDate == right.DueDate &&
            left.Starred == right.Starred &&
            left.Completed == right.Completed &&
            left.DateCompleted == right.DateCompleted &&
            left.CleanedUp == right.CleanedUp &&
            left.InboxIndex == right.InboxIndex &&
            left.TodayIndex == right.TodayIndex &&
            left.ProjectIndex == right.ProjectIndex &&
            left.ContextIndex == right.ContextIndex;

        public static bool SameValues(ProjectDisplayModel left, ProjectDisplayModel right) =>
            SameSyncValues(left, right) &&
            left.UserId == right.UserId &&
            left.ProjectName == right.ProjectName &&
            left.OrderIndex == right.OrderIndex &&
            left.ContextId == right.ContextId &&
            left.ContextName == right.ContextName &&
            left.DueDate == right.DueDate &&
            left.Completed == right.Completed &&
            left.DateCompleted == right.DateCompleted;

        public static bool SameValues(ContextDisplayModel left, ContextDisplayModel right) =>
            SameSyncValues(left, right) &&
            left.UserId == right.UserId &&
            left.ContextName == right.ContextName &&
            left.OrderIndex == right.OrderIndex;

        private static bool SameSyncValues(ISyncableData left, ISyncableData right) =>
            left.Id == right.Id &&
            left.TempLocalId == right.TempLocalId &&
            left.ServerLastUpdated == right.ServerLastUpdated &&
            left.ClientLastUpdated == right.ClientLastUpdated &&
            left.Deleted == right.Deleted;
    }
}
