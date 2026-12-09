using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.State
{
    internal sealed class ClientSession
    {
        private readonly CancellationTokenSource _lifetime = new();

        internal CancellationToken Token => _lifetime.Token;
        internal bool Leaving { get; set; }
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

        internal void End() => _lifetime.Cancel();
        internal void Check() => Token.ThrowIfCancellationRequested();
    }
}
