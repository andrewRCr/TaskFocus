using System;
using System.Collections.Generic;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.State
{
    public sealed class ScalarEdit : IDisposable
    {
        internal ScalarEdit(ClientSession session, EditedRow row, ScalarChange change)
        {
            Session = session;
            Row = row;
            Change = change;
        }

        internal ClientSession Session { get; }
        internal EditedRow Row { get; }
        internal ScalarChange Change { get; }
        internal long Order => Change.Order;
        internal bool Settled { get; set; }
        internal int Callbacks { get; set; }

        public void Dispose()
        {
            lock (Session.Gate)
            {
                if (Callbacks > 0 && --Callbacks == 0)
                {
                    Row.SavedWhileWaiting.Remove(Order);
                    if (!Settled) Change.SettleRename(false);
                }
            }
        }
    }

    internal sealed class EditedRow(Type kind, object identity, long? localCreateId)
    {
        internal Type Kind { get; } = kind;
        internal object Identity { get; set; } = identity;
        internal long? LocalCreateId { get; } = localCreateId;
        internal bool Ended { get; set; }
        internal HashSet<long> SavedWhileWaiting { get; } = new();
        internal Dictionary<string, long> AcceptedOrders { get; } = new();
        internal Dictionary<string, PendingField> Fields { get; } = new();
    }

    internal sealed record PendingField(EditedRow Row, string Field, object? Value, long Revision, long Mutation)
    {
        public int? RowId => Row.Identity is int id ? id : null;
        public string? AccountId => Row.Identity as string;
        public long? LocalCreateId => Row.LocalCreateId;
    }

    internal sealed record ClientWrite(long Revision, DateTimeOffset MadeAt, DateTimeOffset? Deleted, ScalarEdit[] Carried, PendingField[]? Fields = null);
}
