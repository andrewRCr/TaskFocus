using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService
    {
        public Func<ICollectionDisplayModel?> CaptureCollectionTarget(ICollectionDisplayModel working)
        {
            var session = Session;
            var kind = working.GetType();
            EditedRow target;
            lock (session.Gate)
            {
                if (session.Leaving || session != Session || !WorkingRows(kind).Any(row => ReferenceEquals(row, working)) ||
                    EditIdentity(working) is not { } identity) return () => null;

                target = session.GetOrAddRow(kind, identity);
            }

            return () =>
            {
                lock (session.Gate)
                    return session != Session || session.Leaving || target.Ended ? null : FindWorkingRow(target) as ICollectionDisplayModel;
            };
        }

        public ScalarEdit? CaptureEdit(object working, PropertyChangedEventArgs notification)
        {
            if (notification is not ScalarChange change || !change.IsEdit) return null;
            var session = Session;
            lock (session.Gate)
                return CaptureEdit(session, working, change);
        }

        private ScalarEdit? CaptureEdit(ClientSession session, object working, ScalarChange change)
        {
            if (session.Leaving || session != Session || !WorkingRows(working.GetType()).Any(row => ReferenceEquals(row, working)))
                return null;

            var identity = EditIdentity(working);
            return identity == null ? null : session.Capture(working.GetType(), identity, change);
        }

        public ScalarEdit? CaptureRename(ICollectionDisplayModel working, string name)
        {
            var session = Session;
            lock (session.Gate)
                return CaptureEdit(session, working, new ScalarChange(
                    working is ProjectDisplayModel ? nameof(ProjectDisplayModel.ProjectName) : nameof(ContextDisplayModel.ContextName),
                    null, name.Trim()));
        }

        public string? SaveCollectionRename(ScalarEdit? attempt)
        {
            if (attempt == null) return "This collection is no longer available.";
            var session = attempt.Session;
            var project = attempt.Row.Kind == typeof(ProjectDisplayModel);
            var kind = project ? "project" : "context";
            var name = (string)attempt.Change.Value!;
            if (name.Length == 0) return $"Enter a {kind} name.";
            if (CollectionNames.LengthError(name, project) is { } error) return error;

            bool tasksRelabelled = false;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving || attempt.Row.Ended ||
                    FindWorkingRow(attempt.Row) is not ICollectionDisplayModel current)
                    return $"This {kind} is no longer available.";
                var row = current;
                if (attempt.Row.AcceptedOrders.GetValueOrDefault(attempt.Change.PropertyName!) >= attempt.Order) return null;
                if (!IsCollectionNameUnique(row, name)) return $"That {kind} name is already in use.";
                if (row.Name == name)
                {
                    attempt.Row.AcceptedOrders[attempt.Change.PropertyName!] = attempt.Order;
                    return null;
                }
                // a collection rename keeps each child's membership and position
                var tasks = project ? ProjectTasks(row.Id, row.Name) : ContextTasks(row.Id, row.Name);
                var label = project ? nameof(TaskDisplayModel.ProjectName) : nameof(TaskDisplayModel.ContextName);
                foreach (var task in tasks)
                {
                    if (row.Id.HasValue)
                    {
                        task.Relabel(project, name);
                        tasksRelabelled = true;
                        continue;
                    }
                    using var edit = CaptureEdit(session, task, new ScalarChange(label, task[label], name));
                    if (edit != null) tasksRelabelled |= AdmitTaskEdit(edit, task, relabel: true);
                }
                session.Admit(attempt, true);
                if (attempt.Row.Fields.GetValueOrDefault(attempt.Change.PropertyName!) is { } field &&
                    field.Mutation == attempt.Order)
                {
                    if (row.Id is int id)
                    {
                        var children = tasks.Concat(_dataState.GetTasks()!)
                            .Concat(_dataState.GetChangedTaskData().Where(task => task.Deleted.HasValue));
                        var ids = children.Where(task => task.Id.HasValue && (project ? task.ProjectId : task.ContextId) == id)
                            .Select(task => task.Id!.Value).Distinct();
                        session.RenameStamps[(attempt.Row.Kind, id)] = new(field, project, id, ids.ToDictionary(child => child, _ => (long?)0));
                    }
                    RecordCollectionEdit(session, row);
                }
            }
            _dataState.PublishSave(session);
            if (tasksRelabelled) _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
            _dataState.InvokeDataStateChanged(project ? nameof(EDataRefreshType.Projects) : nameof(EDataRefreshType.Contexts));
            return null;
        }

        public void SaveCollectionOrder(IEnumerable<(ICollectionDisplayModel Row, int Position)> changes)
        {
            var session = Session;
            ICollectionDisplayModel? last = null;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                foreach (var (row, position) in changes)
                    if (RecordCollectionPosition(session, row, position)) last = row;
            }
            _dataState.PublishSave(session);
            if (last != null)
                _dataState.InvokeDataStateChanged(last is ProjectDisplayModel ? nameof(EDataRefreshType.Projects) : nameof(EDataRefreshType.Contexts));
        }

        private bool RecordCollectionPosition(ClientSession session, ICollectionDisplayModel row, int position)
        {
            if (row.OrderIndex == position) return false;
            var change = new ScalarChange(nameof(row.OrderIndex), row.OrderIndex, position);
            using var edit = CaptureEdit(session, row, change);
            if (edit == null) return false;
            session.Admit(edit, true);
            RecordCollectionEdit(session, row);
            return true;
        }

        private void RecordCollectionEdit(ClientSession session, ICollectionDisplayModel row)
        {
            void Record<T>(T working, List<T> savedRows, List<T> queue, Func<T> clone) where T : class, ISyncableData
            {
                var saved = FindRow(savedRows, working)!;
                var queued = FindRow(queue, working);
                if (queued == null) queue.Add(queued = clone());
                queued.ClientLastUpdated = DateTimeOffset.Now;
                session.Restamp(queued);
                var identity = (object?)working.Id ?? queued;
                session.ApplyCollectionFields(typeof(T), identity, saved);
                session.ApplyCollectionFields(typeof(T), identity, working);
            }

            if (row is ProjectDisplayModel p) Record(p, _dataState.GetProjects()!, _dataState.GetChangedProjectData(), p.Clone);
            if (row is ContextDisplayModel c) Record(c, _dataState.GetContexts()!, _dataState.GetChangedContextData(), c.Clone);
        }

        private static void ReplaceCollections<T>(ClientSession session, List<T> rows, List<T> queue, Func<T, T> clone, Action<List<T>> set)
            where T : class, ISyncableData
        {
            session.Check();
            rows.RemoveAll(row => queue.Exists(edit => edit.Id == row.Id && edit.Deleted.HasValue));
            foreach (var row in rows) session.ApplyCollectionFields(typeof(T), row.Id!.Value, row);
            foreach (var draft in queue.Where(row => row.Id == null && !row.Deleted.HasValue))
            {
                var copy = clone(draft);
                session.ApplyCollectionFields(typeof(T), draft, copy);
                rows.Add(copy);
            }
            set(rows);
        }

        public void AdmitEdit(ScalarEdit? edit)
        {
            if (edit == null) return;
            var session = edit.Session;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving || edit.Row.Ended) return;
                var working = FindWorkingRow(edit.Row);
                if (working is TaskDisplayModel task)
                {
                    if (AdmitTaskEdit(edit, task))
                        _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Tasks));
                }
                else session.Admit(edit, working != null && edit.Change.IsEdit && IsValid(working, edit.Change));
            }
            _dataState.PublishSave(session);
        }

        private object? FindWorkingRow(EditedRow target) =>
            WorkingRows(target.Kind).FirstOrDefault(row => Equals(EditIdentity(row), target.Identity));

        private bool IsValid(object row, ScalarChange change) => row switch
        {
            UserSettingsDisplayModel when change.Value is int delay => delay is >= 1 and <= 90,
            _ => true
        };

        private bool IsCollectionNameUnique(ICollectionDisplayModel row, string name) => row switch
        {
            ProjectDisplayModel project => _dataHelper.IsUpdatedProjectNameUnique(new()
                { Id = project.Id, TempLocalId = project.TempLocalId, ProjectName = name }),
            ContextDisplayModel context => _dataHelper.IsUpdatedContextNameUnique(new()
                { Id = context.Id, TempLocalId = context.TempLocalId, ContextName = name }),
            _ => false
        };

        private IEnumerable<object> WorkingRows(Type kind)
        {
            if (kind == typeof(TaskDisplayModel)) return _dataState.GetWorkingTasks() ?? [];
            if (kind == typeof(ProjectDisplayModel)) return _dataState.GetWorkingProjects() ?? [];
            if (kind == typeof(ContextDisplayModel)) return _dataState.GetWorkingContexts() ?? [];
            if (kind == typeof(UserDisplayModel) && _dataState.GetWorkingCurrentUser() is { } user) return [user];
            if (kind == typeof(UserSettingsDisplayModel) && _dataState.GetWorkingUserSettings() is { } settings) return [settings];
            return [];
        }

        private object? EditIdentity(object row) => row switch
        {
            ISyncableData { Id: int id } => id,
            TaskDisplayModel task => FindRow(_dataState.GetChangedTaskData(), task),
            ProjectDisplayModel project => FindRow(_dataState.GetChangedProjectData(), project),
            ContextDisplayModel context => FindRow(_dataState.GetChangedContextData(), context),
            ISyncableUserData user => user.Id,
            _ => null
        };

        internal static T? FindRow<T>(List<T>? rows, T source) where T : class, ISyncableData =>
            rows?.Find(row => source.Id.HasValue ? row.Id == source.Id :
                source.TempLocalId.HasValue && row.Id == null && row.TempLocalId == source.TempLocalId);

        private void EndRow(ClientSession session, ISyncableData row)
        {
            if (EditIdentity(row) is { } identity) session.EndRow(row.GetType(), identity);
        }
    }
}
