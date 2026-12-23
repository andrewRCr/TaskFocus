using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public interface IContextData
    {
        Task<ContextModel> GetContextByIdAsync(int contextId, string userId);
        Task<List<ContextModel>> GetAllContextsForUserAsync(string userId);
        Task<ContextModel> AddContextAsync(ContextModel newContext, string userId, Guid? createKey = null);
        Task<bool> DeleteContextAsync(int? contextId, string userId);
        Task<bool> UpdateContextDataAsync(ContextModel frontEndContext, string userId);
    }
}