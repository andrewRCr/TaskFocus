using System;
using System.Threading.Tasks;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    public interface IDataSyncService
    {
        event Action<System.Threading.CancellationToken, string>? CollectionEditLost;
        string? FinalCollectionLoss { get; }
        Task<bool> TrySync(Action<Exception>? onFailure = null);
        Task<bool> SaveBeforeLeavingAsync(Func<Task<bool>> choose, bool required = false);
    }
}
