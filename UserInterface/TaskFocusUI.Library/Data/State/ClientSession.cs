using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.State
{
    internal sealed class ClientSession
    {
        private readonly CancellationTokenSource _lifetime = new();

        internal CancellationToken Token => _lifetime.Token;
        private volatile bool _leaving;
        private volatile bool _ended;

        internal bool Leaving
        {
            get => _leaving;
            set { lock (Gate) _leaving = value; }
        }
        internal string? FinalCollectionLoss { get; set; }
        internal bool HasTimer { get; set; }
        internal Task<bool>? ActiveSync { get; set; }
        internal ISyncableData? Creating { get; set; }
        internal int Writing;
        internal bool SavePending;
        internal bool SaveWriting;
        internal long WriteRevision;
        internal long PublishedWriteRevision;
        internal CancellationTokenSource? SendDelay;
        internal bool RetryScheduled;
        internal bool RetryBlocked;
        internal int RetryStep;
        internal Dictionary<ISyncableData, CreateAttempt> Creates { get; } = new(ReferenceEqualityComparer.Instance);
        internal sealed record CreateAttempt(Guid Key, object? Body, ClientWrite Write, ISyncableData? Sent = null);
        internal int AccountRequest;
        internal DateTime? LastPageDecisionDate { get; set; }
        internal TaskDisplayModel? FailedCompletion { get; set; }
        internal bool PushedUser { get; set; }
        internal bool PushedSettings { get; set; }
        internal HashSet<int> CreatedContextIds { get; } = [];
        internal Dictionary<(Type, int), RenameStamp> RenameStamps { get; } = new();
        internal long PushPass { get; set; }

        internal void ForgetRenameChild(int id, TaskModel? posted = null)
        {
            foreach (var rename in RenameStamps.Values)
                if (posted != null && rename.Includes(posted.ProjectId, posted.ContextId))
                {
                    rename.FirstPushPass ??= PushPass;
                    rename.Children[id] = null;
                }
                else rename.Children.Remove(id);
        }

        internal object Gate { get; } = new();
        private readonly Dictionary<(Type, object), EditedRow> _rows = new();
        private ConditionalWeakTable<ScalarChange, ScalarEdit> _captures = new();
        private readonly ConditionalWeakTable<object, QueueVersion> _queueVersions = new();
        private long _localCreateId;
        internal long AcceptedRevision { get; private set; }
        internal PendingField[] PendingFields
        {
            get
            {
                lock (Gate) return _rows.Values.SelectMany(row => row.Fields.Values).ToArray();
            }
        }

        private sealed class QueueVersion
        {
            internal long Revision;
        }

        internal void Restamp(object queued)
        {
            _queueVersions.GetOrCreateValue(queued).Revision++;
            WriteRevision++;
        }

        internal long RevisionOf(object queued) =>
            _queueVersions.TryGetValue(queued, out var version) ? version.Revision : 0;

        internal void Discard(object queued, object identity)
        {
            if (!_rows.TryGetValue((queued.GetType(), identity), out var row)) return;
            row.Fields.Clear();
            foreach (var edit in CarriedEdits(queued, row))
            {
                edit.Settled = true;
                row.SavedWhileWaiting.Remove(edit.Order);
            }
        }

        internal bool HasCapture(ScalarChange change) => _captures.TryGetValue(change, out _);

        internal ScalarEdit Capture(Type kind, object identity, ScalarChange change)
        {
            if (!_captures.TryGetValue(change, out var captured))
            {
                captured = new ScalarEdit(this, GetOrAddRow(kind, identity), change);
                _captures.Add(change, captured);
            }

            captured.Callbacks++;
            return captured;
        }

        internal EditedRow GetOrAddRow(Type kind, object identity)
        {
            if (!_rows.TryGetValue((kind, identity), out var row))
            {
                long? localCreateId = identity is ISyncableData ? ++_localCreateId : null;
                _rows.Add((kind, identity), row = new EditedRow(kind, identity, localCreateId));
            }
            return row;
        }

        internal void Admit(ScalarEdit edit, bool valid)
        {
            if (edit.Settled) return;
            edit.Settled = true;
            bool saved = edit.Row.SavedWhileWaiting.Remove(edit.Order);
            if (!valid) return;

            Record(edit, edit.Change.PropertyName!, edit.Change.Value, saved);
        }

        internal void Record(ScalarEdit edit, string field, object? value, bool saved = false,
            Func<TaskDisplayModel, bool>? taskGuard = null)
        {
            if (edit.Row.AcceptedOrders.GetValueOrDefault(field) >= edit.Order) return;
            edit.Row.AcceptedOrders[field] = edit.Order;
            var revision = ++AcceptedRevision;
            if (saved) edit.Row.Fields.Remove(field);
            else edit.Row.Fields[field] = new PendingField(edit.Row, field, value, revision, edit.Order, edit.Change.MadeAt,
                taskGuard ?? edit.TaskGuard, taskGuard == null ? null : edit.Row.Fields.GetValueOrDefault(field));
        }

        internal PendingField[] ApplyCollectionFields(Type kind, object identity, object target)
        {
            var fields = _rows.TryGetValue((kind, identity), out var row) ? row.Fields.Values.ToArray() : [];
            foreach (var field in fields) target.GetType().GetProperty(field.Field)!.SetValue(target, field.Value);
            return fields;
        }

        internal EditedRow? TaskRow(object identity) => _rows.GetValueOrDefault((typeof(TaskDisplayModel), identity));

        internal void ProjectTask(object identity, TaskDisplayModel basis, TaskDisplayModel target)
        {
            if (TaskRow(identity) is not { } row) return;
            foreach (var field in row.Fields.Values)
                if (field.EligibleFor(basis) is { } eligible) target[field.Field] = eligible.Value!;
        }

        internal ClientWrite SnapshotTask(TaskDisplayModel queued, TaskModel body, TaskDisplayModel basis)
        {
            var row = TaskRow((object?)queued.Id ?? queued);
            var reopen = row?.Fields.GetValueOrDefault(nameof(TaskModel.Completed))?.Value is true ? row.Reopen : null;
            if (row != null && reopen == null)
                foreach (var field in row.Fields.Values.ToArray())
                    if (field.EligibleFor(basis) is { } eligible)
                        row.Fields[field.Field] = eligible.Row == row ? eligible : eligible with { Row = row };
                    else row.Fields.Remove(field.Field);
            var fields = reopen ?? row?.Fields.Values.ToArray() ?? [];
            foreach (var field in fields) typeof(TaskModel).GetProperty(field.Field)!.SetValue(body, field.Value);
            if (body.Completed && row != null) row.DoneMayBeStored = true;
            body.ClientLastUpdated = fields.MaxBy(field => field.Mutation)?.MadeAt ?? queued.ClientLastUpdated;
            body.ServerLastUpdated = DateTimeOffset.Now;
            return new ClientWrite(RevisionOf(queued), queued.ClientLastUpdated, queued.Deleted, [], fields);
        }

        internal bool HasCollectionFields(Type kind, int id) =>
            _rows.TryGetValue((kind, id), out var row) && row.Fields.Count > 0;

        internal ClientWrite Snapshot(object queued, object body, DateTimeOffset madeAt, DateTimeOffset? deleted)
        {
            object? identity = queued switch
            {
                ISyncableData { Id: int id } => id,
                ISyncableUserData user => user.Id,
                _ => queued
            };
            if (identity == null || !_rows.TryGetValue((queued.GetType(), identity), out var row))
                return new ClientWrite(RevisionOf(queued), madeAt, deleted, []);

            if (queued is ICollectionDisplayModel)
                return new ClientWrite(RevisionOf(queued), madeAt, deleted, [], ApplyCollectionFields(row.Kind, identity, body));

            var carried = CarriedEdits(queued, row)
                .Where(edit => Equals(edit.Change.Value, edit.Change.ValueIn(body))).ToArray();
            return new ClientWrite(RevisionOf(queued), madeAt, deleted, carried);
        }

        private IEnumerable<ScalarEdit> CarriedEdits(object queued, EditedRow row)
        {
            foreach (var change in ScalarChange.CarriedBy(queued))
            {
                if (_captures.TryGetValue(change, out var edit) && ReferenceEquals(edit.Row, row))
                    yield return edit;
            }
        }

        internal void Acknowledge(ClientWrite write)
        {
            foreach (var field in write.Fields ?? [])
                if (field.Row.Fields.GetValueOrDefault(field.Field)?.Revision == field.Revision)
                    field.Row.Fields.Remove(field.Field);

            foreach (var edit in write.Carried)
            {
                if (edit.Row.Ended) continue;
                if (!edit.Settled && edit.Callbacks > 0) edit.Row.SavedWhileWaiting.Add(edit.Order);
                var field = edit.Change.PropertyName!;
                if (edit.Row.Fields.TryGetValue(field, out var pending) && pending.Mutation == edit.Order)
                    edit.Row.Fields.Remove(field);
            }
        }

        internal void Handoff(ISyncableData queued, int? serverId)
        {
            if (serverId is not int id || !_rows.Remove((queued.GetType(), queued), out var row)) return;
            row.Identity = id;
            if (queued is TaskDisplayModel && _rows.Remove((row.Kind, id), out var existing))
            {
                foreach (var (field, order) in existing.AcceptedOrders)
                    if (order > row.AcceptedOrders.GetValueOrDefault(field))
                    {
                        row.AcceptedOrders[field] = order;
                        if (existing.Fields.TryGetValue(field, out var pending)) row.Fields[field] = pending with { Row = row };
                        else row.Fields.Remove(field);
                    }
                row.Reopen = new[] { row.Reopen, existing.Reopen }.OfType<PendingField[]>()
                    .MaxBy(fields => fields[0].Mutation)?.Select(field => field with { Row = row }).ToArray();
                row.DoneMayBeStored |= existing.DoneMayBeStored;
                row.ConfirmedReopen |= existing.ConfirmedReopen;
                existing.Replacement = row;
            }
            _rows.Add((row.Kind, id), row);
        }

        internal void RemoveDeletedRows(Func<Type, int, bool> exists)
        {
            foreach (var (kind, id) in _rows.Keys.ToArray())
                if (id is int serverId && !exists(kind, serverId)) EndRow(kind, id);
        }

        internal void RemoveMissingRows<T>(List<T>? saved, List<T>? working) where T : ISyncableData
        {
            foreach (var (kind, identity) in _rows.Keys.ToArray())
            {
                if (kind != typeof(T)) continue;
                bool Exists(List<T>? rows) => rows?.Exists(row => identity is int id ? row.Id == id :
                    identity is T local && row.Id == null && row.TempLocalId == local.TempLocalId) == true;
                if (!Exists(saved) && !Exists(working)) EndRow(kind, identity);
            }
        }

        internal void EndRow(Type kind, object identity)
        {
            if (kind == typeof(TaskDisplayModel) && FailedCompletion?.Id is int failedId && Equals(identity, failedId))
                FailedCompletion = null;
            if (identity is int id) RenameStamps.Remove((kind, id));
            if (!_rows.Remove((kind, identity), out var row)) return;
            EndRow(row);
        }

        private static void EndRow(EditedRow row)
        {
            row.Ended = true;
            row.Fields.Clear();
            row.SavedWhileWaiting.Clear();
        }

        internal void End()
        {
            lock (Gate)
            {
                _leaving = _ended = true;
                foreach (var row in _rows.Values) EndRow(row);
                _rows.Clear();
                RenameStamps.Clear();
                _captures = new();
            }
            _lifetime.Cancel();
        }
        internal void Check()
        {
            if (_ended) throw new OperationCanceledException(Token);
            Token.ThrowIfCancellationRequested();
        }
    }

    internal static class WorkspaceSaveState
    {
        internal static bool HasQueuedWrites(this IDataState state, bool forSnapshot = false) =>
            state.GetChangedUserData() != null || state.GetChangedSettingsData() != null ||
            state.GetChangedTaskData().Includes(forSnapshot) || state.GetChangedProjectData().Includes(forSnapshot) ||
            state.GetChangedContextData().Includes(forSnapshot);

        private static bool Includes<T>(this List<T> queue, bool forSnapshot) where T : ISyncableData =>
            forSnapshot ? queue.Exists(row => row.Id.HasValue || !row.Deleted.HasValue) : queue.Count != 0;

        internal static void PublishSave(this IDataState state, ClientSession session)
        {
            // callers that batch admissions publish after releasing their outer session lock
            if (Monitor.IsEntered(session.Gate)) return;
            var events = (IDataStateInternal)state;
            bool changed, requested;
            lock (session.Gate)
            {
                if (state.GetSession() != session || session.Token.IsCancellationRequested) return;
                bool writing = session.Writing > 0;
                bool pending = writing || session.Creates.Count > 0 ||
                    state.HasQueuedWrites(forSnapshot: true);
                changed = (pending, writing) != (session.SavePending, session.SaveWriting);
                (session.SavePending, session.SaveWriting) = (pending, writing);
                requested = session.PublishedWriteRevision != session.WriteRevision;
                session.PublishedWriteRevision = session.WriteRevision;
            }
            if (requested) events.SaveRequested?.Invoke(session);
            if (changed) events.SaveSnapshotChanged?.Invoke();
        }
    }

    internal sealed class SaveWrite(IDataState state, ClientSession session) : IDisposable
    {
        private bool _started;

        internal void Start()
        {
            lock (session.Gate)
            {
                session.Check();
                if (_started) return;
                _started = true;
                session.Writing++;
            }
            state.PublishSave(session);
        }

        internal void Stop()
        {
            lock (session.Gate)
            {
                if (_started) session.Writing--;
                _started = false;
            }
            state.PublishSave(session);
        }

        public void Dispose() => Stop();
    }
}
