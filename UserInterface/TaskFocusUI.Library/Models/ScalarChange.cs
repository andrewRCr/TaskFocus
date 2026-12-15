using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace TaskFocusUI.Library.Models
{
    internal sealed class ScalarChange(string field, object? before, object? value)
        : PropertyChangedEventArgs(field)
    {
        private static long _nextOrder;
        private static readonly object Gate = new();
        private static readonly ConditionalWeakTable<object, Dictionary<string, ScalarChange>> Changes = new();

        internal long Order { get; } = Interlocked.Increment(ref _nextOrder);
        internal DateTimeOffset MadeAt { get; } = DateTimeOffset.Now;
        internal object? Before { get; } = before;
        internal object? Value { get; } = value;
        internal bool IsEdit => !Equals(Before, Value);

        internal static void Set<T>(object row, ref T field, T value, string name,
            PropertyChangedEventHandler? notify)
        {
            var change = new ScalarChange(name, field, value);
            field = value;
            if (change.IsEdit)
            {
                lock (Gate) Changes.GetOrCreateValue(row)[name] = change;
            }
            notify?.Invoke(row, change);
        }

        internal static void Copy<T>(object row, ref T field, T value, string name, PropertyChangedEventHandler? notify)
        {
            field = value;
            notify?.Invoke(row, new PropertyChangedEventArgs(name));
        }

        internal static void CopyChanges(object source, object target)
        {
            if (ReferenceEquals(source, target)) return;
            lock (Gate)
            {
                Changes.Remove(target);
                if (Changes.TryGetValue(source, out var changes))
                    Changes.Add(target, new Dictionary<string, ScalarChange>(changes));
            }
        }

        internal static void CopyChange(object source, object target, string name)
        {
            lock (Gate)
            {
                var targetChanges = Changes.GetOrCreateValue(target);
                if (Changes.TryGetValue(source, out var changes) && changes.TryGetValue(name, out var change))
                    targetChanges[name] = change;
                else
                    targetChanges.Remove(name);
            }
        }

        internal static void CopyNewerChange(object source, object target, string name)
        {
            lock (Gate)
            {
                if (!Changes.TryGetValue(source, out var changes) || !changes.TryGetValue(name, out var change)) return;
                var targetChanges = Changes.GetOrCreateValue(target);
                if (!targetChanges.TryGetValue(name, out var previous) || change.Order > previous.Order)
                    targetChanges[name] = change;
            }
        }

        internal static void ClearChanges(object row)
        {
            lock (Gate) Changes.Remove(row);
        }

        internal static ScalarChange[] CarriedBy(object row)
        {
            lock (Gate) return Changes.TryGetValue(row, out var changes) ? changes.Values.ToArray() : [];
        }

        internal object? ValueIn(object body) => (body, PropertyName) switch
        {
            (TaskModel task, nameof(TaskModel.TaskName)) => task.TaskName,
            (TaskModel task, nameof(TaskModel.Starred)) => task.Starred,
            (TaskModel task, nameof(TaskModel.DueDate)) => task.DueDate,
            (TaskModel task, nameof(TaskModel.Completed)) => task.Completed,
            (ProjectModel project, nameof(ProjectModel.ProjectName)) => project.ProjectName,
            (ContextModel context, nameof(ContextModel.ContextName)) => context.ContextName,
            (UserModel user, nameof(UserModel.FirstName)) => user.FirstName,
            (UserModel user, nameof(UserModel.LastName)) => user.LastName,
            (UserSettingsModel settings, nameof(UserSettingsModel.CleanUpImmediately)) => settings.CleanUpImmediately,
            (UserSettingsModel settings, nameof(UserSettingsModel.CleanUpDelayDays)) => settings.CleanUpDelayDays,
            (UserSettingsModel settings, nameof(UserSettingsModel.DeleteDelayDays)) => settings.DeleteDelayDays,
            _ => throw new InvalidOperationException()
        };
    }
}
