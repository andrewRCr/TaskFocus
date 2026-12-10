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
        internal bool HasTimer { get; set; }
        internal Task<bool>? ActiveSync { get; set; }
        internal ISyncableData? Creating { get; set; }
        internal int AccountRequest;
        internal DateTime? LastPageDecisionDate { get; set; }
        internal bool PushedUser { get; set; }
        internal bool PushedSettings { get; set; }
        internal List<TaskModel> PushedTasks { get; } = [];
        internal List<ProjectModel> PushedProjects { get; } = [];
        internal List<ContextModel> PushedContexts { get; } = [];
        internal HashSet<int> CreatedContextIds { get; } = [];

        internal object Gate { get; } = new();
        private readonly Dictionary<(Type, object), EditedRow> _rows = new();
        private ConditionalWeakTable<ScalarChange, ScalarEdit> _captures = new();
        private readonly ConditionalWeakTable<object, QueueVersion> _queueVersions = new();
        // explicit Save uses the winner while the legacy row still awaits a pull
        private readonly ConditionalWeakTable<ICollectionDisplayModel, string> _winnerNames = new();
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

        internal void Restamp(object queued) => _queueVersions.GetOrCreateValue(queued).Revision++;

        internal long RevisionOf(object queued) =>
            _queueVersions.TryGetValue(queued, out var version) ? version.Revision : 0;

        internal string SavedName(ICollectionDisplayModel saved, string name) =>
            _winnerNames.TryGetValue(saved, out var winner) ? winner : name;

        internal void SetWinnerName(ICollectionDisplayModel saved, string name)
        {
            _winnerNames.Remove(saved);
            _winnerNames.Add(saved, name);
        }

        internal void ClearWinnerName(ICollectionDisplayModel saved) => _winnerNames.Remove(saved);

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
            edit.Change.SettleRename(valid);
            bool saved = edit.Row.SavedWhileWaiting.Remove(edit.Order);
            if (!valid) return;

            var field = edit.Change.PropertyName!;
            if (edit.Row.AcceptedOrders.GetValueOrDefault(field) >= edit.Order) return;
            edit.Row.AcceptedOrders[field] = edit.Order;
            var revision = ++AcceptedRevision;
            if (saved) edit.Row.Fields.Remove(field);
            else edit.Row.Fields[field] = new PendingField(edit.Row, field, edit.Change.Value, revision, edit.Order);
        }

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
                _captures = new();
                _winnerNames.Clear();
            }
            _lifetime.Cancel();
        }
        internal void Check()
        {
            if (_ended) throw new OperationCanceledException(Token);
            Token.ThrowIfCancellationRequested();
        }
    }
}
