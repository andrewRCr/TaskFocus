using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TaskFocusAPI.Library.DataAccess
{
    public class SqlDataAccess : IDisposable, ISqlDataAccess
    {
        private SqlConnection _connection;
        private DbTransaction _transaction;
        private IConfiguration _config;
        private readonly ILogger<SqlDataAccess> _logger;
        private bool _isConnectionClosed = false;

        internal SqlConnectionRetryProvider ConnectionRetry { get; init; } = SqlConnectionRetryProvider.Instance;

        public SqlDataAccess(IConfiguration config, ILogger<SqlDataAccess> logger)
        {
            _config = config;
            _logger = logger;
        }

        public string GetConnectionString(string name)
        {
            return _config.GetConnectionString(name);
        }

        internal SqlConnection CreateConnection(string connectionStringName)
        {
            var connection = new SqlConnection(GetConnectionString(connectionStringName));
            ConnectionRetry.Configure(connection);
            return connection;
        }

        private async Task<SqlConnection> OpenConnectionAsync(string connectionStringName)
        {
            var connection = CreateConnection(connectionStringName);
            // SqlClient queues async opens behind a stalled login, and neither the connect timeout nor the retry budget ends that wait
            using var limit = new CancellationTokenSource(ConnectionRetry.OpenLimit);
            try
            {
                await connection.OpenAsync(limit.Token);
                return connection;
            }
            catch (Exception ex)
            {
                connection.Dispose();
                if (ex is OperationCanceledException)
                {
                    throw new TimeoutException("The database connection did not open in time.", ex);
                }
                throw;
            }
        }

        public async Task<List<T>> LoadDataAsync<T, U>(string storedProcedure, U parameters, string connectionStringName)
        {
            using (IDbConnection connection = await OpenConnectionAsync(connectionStringName))
            {
                List<T> rows = (await connection.QueryAsync<T>(storedProcedure, parameters,
                    commandType: CommandType.StoredProcedure)).ToList();

                return rows;
            }
        }

        public async Task SaveDataAsync<T>(string storedProcedure, T parameters, string connectionStringName)
        {
            using (IDbConnection connection = await OpenConnectionAsync(connectionStringName))
            {
                await connection.ExecuteAsync(storedProcedure, parameters, commandType: CommandType.StoredProcedure);
            }
        }

        public async Task StartTransactionAsync(string connectionStringName)
        {
            _connection = await OpenConnectionAsync(connectionStringName);
            _isConnectionClosed = false;

            _transaction = await _connection.BeginTransactionAsync();
        }

        public async Task<List<T>> LoadDataInTransactionAsync<T, U>(string storedProcedure, U parameters)
        {
            List<T> rows = (await _connection.QueryAsync<T>(storedProcedure, parameters,
                commandType: CommandType.StoredProcedure, transaction: _transaction)).ToList();

            return rows;
        }

        public async Task SaveDataInTransactionAsync<T>(string storedProcedure, T parameters)
        {
            await _connection.ExecuteAsync(storedProcedure, parameters,
                commandType: CommandType.StoredProcedure, transaction: _transaction);
        }

        public async Task CommitTransactionAsync()
        {
            if (_transaction != null) { await _transaction.CommitAsync(); }
            if (_connection != null) { await _connection.CloseAsync(); }

            _isConnectionClosed = true;
        }

        // SqlClient's RollbackAsync and CloseAsync run synchronously, so disposing asynchronously would free no thread
        public void Dispose()
        {
            try
            {
                if (!_isConnectionClosed)
                {
                    _transaction?.Rollback();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Transaction rollback failed during disposal.");
            }
            finally
            {
                var transaction = _transaction;
                var connection = _connection;
                _transaction = null;
                _connection = null;
                _isConnectionClosed = true;

                try
                {
                    transaction?.Dispose();
                }
                finally
                {
                    connection?.Dispose();
                }
            }
        }
    }
}
