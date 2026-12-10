using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using System.Linq;

namespace TaskFocusAPI.Library.DataAccess
{
    public class SqlDataAccess : IDisposable, ISqlDataAccess
    {
        private IDbConnection _connection;
        private IDbTransaction _transaction;
        private IConfiguration _config;
        private readonly ILogger<SqlDataAccess> _logger;
        private bool _isConnectionClosed = false;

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
            SqlConnectionRetryProvider.Instance.Configure(connection);
            return connection;
        }

        private SqlConnection OpenConnection(string connectionStringName)
        {
            var connection = CreateConnection(connectionStringName);
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public List<T> LoadData<T, U>(string storedProcedure, U parameters, string connectionStringName)
        {
            using (IDbConnection connection = OpenConnection(connectionStringName))
            {
                List<T> rows = connection.Query<T>(storedProcedure, parameters,
                    commandType: CommandType.StoredProcedure).ToList();

                return rows;
            }
        }

        public void SaveData<T>(string storedProcedure, T parameters, string connectionStringName)
        {
            using (IDbConnection connection = OpenConnection(connectionStringName))
            {
                connection.Execute(storedProcedure, parameters, commandType: CommandType.StoredProcedure);
            }
        }

        public List<T> SaveDataAndLoadInsertedRow<T>(string storedProcedure, T parameters, string connectionStringName)
        {
            using (IDbConnection connection = OpenConnection(connectionStringName))
            {
                List<T> rows = connection.Query<T>(storedProcedure, parameters, commandType: CommandType.StoredProcedure).ToList();
                return rows;
            }
        }

        public void StartTransaction(string connectionStringName)
        {
            _connection = OpenConnection(connectionStringName);
            _isConnectionClosed = false;

            _transaction = _connection.BeginTransaction();
        }

        public List<T> LoadDataInTransaction<T, U>(string storedProcedure, U parameters)
        {
            List<T> rows = _connection.Query<T>(storedProcedure, parameters,
                commandType: CommandType.StoredProcedure, transaction: _transaction).ToList();

            return rows;
        }

        public void SaveDataInTransaction<T>(string storedProcedure, T parameters)
        {
            _connection.Execute(storedProcedure, parameters,
                commandType: CommandType.StoredProcedure, transaction: _transaction);
        }

        public void CommitTransaction()
        {
            _transaction?.Commit();
            _connection?.Close();

            _isConnectionClosed = true;
        }

        public void RollbackTransaction()
        {
            _transaction?.Rollback();
            _connection?.Close();

            _isConnectionClosed = true;
        }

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
