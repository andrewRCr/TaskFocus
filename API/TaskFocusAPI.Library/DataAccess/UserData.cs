using Dapper;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public class UserData : IUserData
    {
        private readonly ISqlDataAccess _sqlDataAccess;

        public UserData(ISqlDataAccess sqlDataAccess)
        {
            _sqlDataAccess = sqlDataAccess;
        }

        public async Task<List<UserModel>> GetUserByIdAsync(string id)
        {
            var p = new { Id = id };
            var userData = await _sqlDataAccess.LoadDataAsync<UserModel, dynamic>("dbo.spUser_GetById", p, "TaskFocusData");

            return userData;
        }

        public async Task<UserSettingsModel> GetUserSettingsByIdAsync(string id)
        { 
            var p = new { Id = id };
            var userSettingsData = (await _sqlDataAccess.LoadDataAsync<UserSettingsModel, dynamic>(
                    "dbo.spUserSettings_GetById", p, "TaskFocusData")).FirstOrDefault();

            return userSettingsData;
        }

        public async Task<bool> UpdateSettingsDataAsync(UserSettingsModel frontEndSettings, string userId)
        {
            var dbSettings = await GetUserSettingsByIdAsync(userId);

            if (dbSettings == null)
            {
                return false;
            }

            dbSettings.CleanUpImmediately = frontEndSettings.CleanUpImmediately;
            dbSettings.CleanUpDelayDays = frontEndSettings.CleanUpDelayDays;
            dbSettings.DeleteDelayDays = frontEndSettings.DeleteDelayDays;

            // sync meta-data
            dbSettings.ClientLastUpdated = frontEndSettings.ClientLastUpdated;
            dbSettings.ServerLastUpdated = frontEndSettings.ServerLastUpdated;

            try
            {
                await _sqlDataAccess.SaveDataAsync("dbo.spUserSettings_Update", dbSettings, "TaskFocusData");
            }
            catch (System.Exception ex)
            {
                throw new Exception(ex.Message);
            }

            return true;
        }

        public async Task CreateUserAsync(UserModel user)
        {
            var p = new { Id = user.Id, user.FirstName, user.LastName, user.Email };
            await _sqlDataAccess.SaveDataAsync("dbo.spUser_Insert", p, "TaskFocusData");

            // make default settings entry
            var v = new { Id = user.Id };
            await _sqlDataAccess.SaveDataAsync("dbo.spUserSettings_Insert", v, "TaskFocusData");
        }

        public Task EnsureProfileAsync(string id, string firstName, string lastName, string email) =>
            _sqlDataAccess.SaveDataAsync("dbo.spUser_EnsureProfile", new { Id = id, FirstName = firstName, LastName = lastName, Email = email }, "TaskFocusData");

        public async Task<bool> ProjectEmailAsync(string id, string email, long revision, CancellationToken ct)
        {
            var settings = new SqlConnectionStringBuilder(_sqlDataAccess.GetConnectionString("TaskFocusData"))
                { ConnectTimeout = 5, ConnectRetryCount = 0 };
            using var connection = new SqlConnection(settings.ConnectionString);
            try
            {
                await connection.OpenAsync(ct);
            }
            catch (InvalidOperationException)
            {
                // SqlClient reports a pool wait timeout during connection acquisition
                ct.ThrowIfCancellationRequested();
                return false;
            }

            return await connection.QuerySingleAsync<bool>(new CommandDefinition("dbo.spUser_ProjectEmail",
                new { Id = id, Email = email, Revision = revision }, commandTimeout: 5,
                commandType: CommandType.StoredProcedure, cancellationToken: ct));
        }

        public async Task UpdateUserAsync(UserModel user)
        {
            try
            {
                await _sqlDataAccess.SaveDataAsync("dbo.spUser_Update", user, "TaskFocusData");
            }
            catch (System.Exception ex)
            {
                throw new Exception(ex.Message);
            }
        }

        public async Task<bool> UpdateUserNameAsync(UserModel user)
        {
            var p = new { user.Id, user.FirstName, user.LastName, user.ServerLastUpdated, user.ClientLastUpdated };
            return (await _sqlDataAccess.LoadDataAsync<int, dynamic>("dbo.spUser_UpdateName", p, "TaskFocusData")).Single() != 0;
        }
    }
}
