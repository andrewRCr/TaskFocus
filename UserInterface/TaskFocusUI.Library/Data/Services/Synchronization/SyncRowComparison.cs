using System;
using System.Collections.Generic;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    internal static class SyncRowComparison
    {
        // the page keeps its rows when they already hold what was saved. the server gives each saved change its own timestamps and
        // completion time, so the rows take those over and end up as a rebuild would leave them
        public static bool KeepRows<T>(List<T> saved, List<T> working, Func<T, T, bool> sameContent) where T : ISyncableData
        {
            if (saved.Count != working.Count) return false;

            var byKey = new Dictionary<(int? Id, int? TempLocalId), T>(saved.Count);
            foreach (var row in saved)
            {
                var key = Key(row);
                if (key == (null, null) || !byKey.TryAdd(key, row)) return false;
            }

            var kept = new List<(T Row, T Saved)>(working.Count);
            foreach (var row in working)
            {
                if (!byKey.Remove(Key(row), out var savedRow) || !sameContent(savedRow, row)) return false;
                kept.Add((row, savedRow));
            }

            foreach (var (row, savedRow) in kept)
            {
                (row.ServerLastUpdated, row.ClientLastUpdated) = (savedRow.ServerLastUpdated, savedRow.ClientLastUpdated);
                if (row is TaskDisplayModel task && savedRow is TaskDisplayModel savedTask) task.DateCompleted = savedTask.DateCompleted;
            }
            return true;
        }

        private static (int? Id, int? TempLocalId) Key(ISyncableData row) =>
            (row.Id, row.Id.HasValue ? null : row.TempLocalId);

        public static bool SameValues(TaskDisplayModel left, TaskDisplayModel right) =>
            SameContent(left, right) && SameSyncValues(left, right) && left.UserId == right.UserId && left.DateCompleted == right.DateCompleted;

        public static bool SameContent(TaskDisplayModel left, TaskDisplayModel right) =>
            SameRow(left, right) &&
            left.TaskName == right.TaskName &&
            left.ProjectId == right.ProjectId &&
            left.ProjectName == right.ProjectName &&
            left.ContextId == right.ContextId &&
            left.ContextName == right.ContextName &&
            left.DueDate == right.DueDate &&
            left.Starred == right.Starred &&
            left.Completed == right.Completed &&
            left.DateCompleted.HasValue == right.DateCompleted.HasValue &&
            left.CleanedUp == right.CleanedUp &&
            left.InboxIndex == right.InboxIndex &&
            left.TodayIndex == right.TodayIndex &&
            left.ProjectIndex == right.ProjectIndex &&
            left.ContextIndex == right.ContextIndex;

        public static bool SameValues(ProjectDisplayModel left, ProjectDisplayModel right) =>
            SameContent(left, right) && SameSyncValues(left, right) && left.UserId == right.UserId;

        public static bool SameContent(ProjectDisplayModel left, ProjectDisplayModel right) =>
            SameRow(left, right) &&
            left.ProjectName == right.ProjectName &&
            left.OrderIndex == right.OrderIndex &&
            left.ContextId == right.ContextId &&
            left.ContextName == right.ContextName &&
            left.DueDate == right.DueDate &&
            left.Completed == right.Completed &&
            left.DateCompleted == right.DateCompleted;

        public static bool SameValues(ContextDisplayModel left, ContextDisplayModel right) =>
            SameContent(left, right) && SameSyncValues(left, right) && left.UserId == right.UserId;

        public static bool SameContent(ContextDisplayModel left, ContextDisplayModel right) =>
            SameRow(left, right) &&
            left.ContextName == right.ContextName &&
            left.OrderIndex == right.OrderIndex;

        public static bool SameStamps(ISyncableUserData left, ISyncableUserData right) =>
            left.ServerLastUpdated == right.ServerLastUpdated && left.ClientLastUpdated == right.ClientLastUpdated;

        private static bool SameRow(ISyncableData left, ISyncableData right) =>
            left.Id == right.Id && left.TempLocalId == right.TempLocalId && left.Deleted == right.Deleted;

        private static bool SameSyncValues(ISyncableData left, ISyncableData right) =>
            left.ServerLastUpdated == right.ServerLastUpdated && left.ClientLastUpdated == right.ClientLastUpdated;
    }
}
