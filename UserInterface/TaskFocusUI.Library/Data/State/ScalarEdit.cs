using System;
using System.Collections.Generic;
using System.Linq;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.State
{
    public sealed class ScalarEdit : IDisposable
    {
        internal ScalarEdit(ClientSession session, EditedRow row, ScalarChange change)
        {
            Session = session;
            _row = row;
            Change = change;
        }

        internal ClientSession Session { get; }
        private readonly EditedRow _row;
        internal EditedRow Row => _row.Replacement ?? _row;
        internal ScalarChange Change { get; }
        internal long Order => Change.Order;
        internal Func<TaskDisplayModel, bool>? TaskGuard { get; set; }
        internal bool Settled { get; set; }
        internal int Callbacks { get; set; }

        public void Dispose()
        {
            lock (Session.Gate)
            {
                if (Callbacks > 0 && --Callbacks == 0)
                    Row.SavedWhileWaiting.Remove(Order);
            }
        }
    }

    internal sealed class EditedRow(Type kind, object identity, long? localCreateId)
    {
        internal EditedRow? Replacement { get; set; }
        internal Type Kind { get; } = kind;
        internal object Identity { get; set; } = identity;
        internal long? LocalCreateId { get; } = localCreateId;
        internal bool Ended { get; set; }
        internal bool DoneMayBeStored { get; set; }
        internal PendingField[]? Reopen { get; set; }
        internal bool ConfirmedReopen { get; set; }
        internal HashSet<long> SavedWhileWaiting { get; } = new();
        internal Dictionary<string, long> AcceptedOrders { get; } = new();
        internal Dictionary<string, PendingField> Fields { get; } = new();
    }

    internal sealed record PendingField(EditedRow Row, string Field, object? Value, long Revision, long Mutation, DateTimeOffset MadeAt, Func<TaskDisplayModel, bool>? TaskGuard = null, PendingField? Fallback = null)
    {
        internal PendingField? EligibleFor(TaskDisplayModel basis) =>
            TaskGuard?.Invoke(basis) == false ? Fallback?.EligibleFor(basis) : this;

        public int? RowId => Row.Identity is int id ? id : null;
        public string? AccountId => Row.Identity as string;
        public long? LocalCreateId => Row.LocalCreateId;
    }

    internal sealed record ClientWrite(long Revision, DateTimeOffset MadeAt, DateTimeOffset? Deleted, ScalarEdit[] Carried, PendingField[]? Fields = null);

    internal sealed record RenameStamp(PendingField Name, bool Project, int ParentId, Dictionary<int, long?> Children)
    {
        internal long? FirstPushPass { get; set; }
        // a child posted during this rename only needs a stamp if the rename is retried
        internal int[] DueChildren(bool due, long pass) => Children
            .Where(entry => entry.Value == 0 || due && (entry.Value ?? FirstPushPass) < pass)
            .Select(entry => entry.Key).ToArray();

        internal bool Includes(int? projectId, int? contextId) => (Project ? projectId : contextId) == ParentId;
    }
}
