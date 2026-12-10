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
            if (notification is not ScalarChange change || (!change.IsEdit && !change.ExplicitSave)) return null;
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
            {
                var saved = working switch
                {
                    ProjectDisplayModel project => FindRow(_dataState.GetProjects(), project),
                    ContextDisplayModel context => (ICollectionDisplayModel?)FindRow(_dataState.GetContexts(), context),
                    _ => null
                };
                if (saved == null) return null;
                var change = working is ProjectDisplayModel projectRow
                    ? new ScalarChange(nameof(projectRow.ProjectName), projectRow.ProjectName, name, true,
                        session.SavedName(saved, ((ProjectDisplayModel)saved).ProjectName))
                    : new ScalarChange(nameof(ContextDisplayModel.ContextName), ((ContextDisplayModel)working).ContextName,
                        name, true, session.SavedName(saved, ((ContextDisplayModel)saved).ContextName));
                return CaptureEdit(session, working, change);
            }
        }

        public void ApplyRename(ICollectionDisplayModel working, ScalarEdit? attempt, string currentName)
        {
            var session = Session;
            ScalarChange? change;
            lock (session.Gate)
            {
                if (session.Leaving || session != Session) return;
                change = attempt?.Session == session && !attempt.Row.Ended && attempt.Row.Kind == working.GetType() &&
                    Equals(attempt.Row.Identity, EditIdentity(working)) ? attempt.Change : null;
            }

            if (working is ProjectDisplayModel project) project.ApplyName(currentName, change);
            else if (working is ContextDisplayModel context) context.ApplyName(currentName, change);
        }

        public void AdmitEdit(ScalarEdit? edit)
        {
            if (edit == null) return;
            var session = edit.Session;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving || edit.Row.Ended) return;
                var working = FindWorkingRow(edit.Row);
                session.Admit(edit, working != null && edit.Change.IsEdit && IsValid(working, edit.Change));
            }
        }

        private object? FindWorkingRow(EditedRow target) =>
            WorkingRows(target.Kind).FirstOrDefault(row => Equals(EditIdentity(row), target.Identity));

        private bool IsValid(object row, ScalarChange change) => row switch
        {
            ProjectDisplayModel project => change.Value is string name && !string.IsNullOrWhiteSpace(name) &&
                _dataHelper.IsUpdatedProjectNameUnique(new ProjectDisplayModel
                {
                    Id = project.Id, TempLocalId = project.TempLocalId, ProjectName = name
                }),
            ContextDisplayModel context => change.Value is string name && !string.IsNullOrWhiteSpace(name) &&
                _dataHelper.IsUpdatedContextNameUnique(new ContextDisplayModel
                {
                    Id = context.Id, TempLocalId = context.TempLocalId, ContextName = name
                }),
            UserSettingsDisplayModel when change.Value is int delay => delay is >= 1 and <= 90,
            _ => true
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

        private static T? FindRow<T>(List<T>? rows, T source) where T : class, ISyncableData =>
            rows?.Find(row => source.Id.HasValue ? row.Id == source.Id :
                source.TempLocalId.HasValue && row.Id == null && row.TempLocalId == source.TempLocalId);

        private void EndRow(ClientSession session, ISyncableData row)
        {
            if (EditIdentity(row) is { } identity) session.EndRow(row.GetType(), identity);
        }
    }
}
