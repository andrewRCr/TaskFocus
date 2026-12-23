using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public class ContextData : IContextData
    {
        private readonly ISqlDataAccess _sqlDataAccess;

        public ContextData(ISqlDataAccess sqlDataAccess)
        {
            _sqlDataAccess = sqlDataAccess;
        }

        public async Task<ContextModel> GetContextByIdAsync(int contextId, string userId)
        {
            var p = new { Id = contextId, UserId = userId };
            var context = (await _sqlDataAccess.LoadDataAsync<ContextModel, dynamic>("dbo.spContext_GetByIdForUser", p, "TaskFocusData")).FirstOrDefault();

            return context;
        }

        public async Task<List<ContextModel>> GetAllContextsForUserAsync(string userId)
        {
            var p = new { Id = userId };
            var contexts = await _sqlDataAccess.LoadDataAsync<ContextModel, dynamic>("dbo.spContext_GetAllForUser", p, "TaskFocusData");

            return contexts;
        }

        public async Task<ContextModel> AddContextAsync(ContextModel newContext, string userId, Guid? createKey = null)
        {
            newContext.UserId = userId;

            var parameters = new DynamicParameters(newContext);
            parameters.Add("CreateKey", createKey);
            var insertedRow = await _sqlDataAccess.LoadDataAsync<ContextModel, DynamicParameters>("dbo.spContext_Insert", parameters, "TaskFocusData");
            return insertedRow.FirstOrDefault();
        }

        public async Task<bool> UpdateContextDataAsync(ContextModel frontEndContext, string userId)
        {
            if (frontEndContext.Id == null)
            {
                return false;
            }

            var dbContext = await GetContextByIdAsync(frontEndContext.Id.Value, userId);

            if (dbContext == null)
            {
                return false;
            }

            dbContext.ContextName = frontEndContext.ContextName.Trim();
            dbContext.OrderIndex = frontEndContext.OrderIndex;

            // sync meta-data
            dbContext.ClientLastUpdated = frontEndContext.ClientLastUpdated;
            dbContext.ServerLastUpdated = frontEndContext.ServerLastUpdated;

            dbContext.UserId = userId;
            return (await _sqlDataAccess.LoadDataAsync<int, ContextModel>("dbo.spContext_UpdateForUser", dbContext, "TaskFocusData")).Single() != 0;
        }

        public async Task<bool> DeleteContextAsync(int? contextId, string userId)
        {
            var p = new { Id = contextId, UserId = userId };
            return (await _sqlDataAccess.LoadDataAsync<int, dynamic>("dbo.spContext_DeleteForUser", p, "TaskFocusData")).Single() != 0;
        }
    }
}
