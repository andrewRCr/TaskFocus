using System.Collections.Generic;
using System.Threading.Tasks;

namespace TaskFocusAPI.Library.DataAccess
{
    public interface ISqlDataAccess
    {
        Task CommitTransactionAsync();
        void Dispose();
        string GetConnectionString(string name);
        Task<List<T>> LoadDataAsync<T, U>(string storedProcedure, U parameters, string connectionStringName);
        Task<List<T>> LoadDataInTransactionAsync<T, U>(string storedProcedure, U parameters);
        Task SaveDataAsync<T>(string storedProcedure, T parameters, string connectionStringName);
        Task SaveDataInTransactionAsync<T>(string storedProcedure, T parameters);
        Task StartTransactionAsync(string connectionStringName);
    }
}