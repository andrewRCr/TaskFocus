using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public interface IUserData
    {
        Task CreateUserAsync(UserModel user);
        Task EnsureProfileAsync(string id, string firstName, string lastName, string email);
        Task<bool> ProjectEmailAsync(string id, string email, long revision, CancellationToken ct);
        Task<List<UserModel>> GetUserByIdAsync(string id);
        Task<UserSettingsModel> GetUserSettingsByIdAsync(string id);
        Task<bool> UpdateSettingsDataAsync(UserSettingsModel frontEndSettings, string userId);
        Task UpdateUserAsync(UserModel user);
        Task<bool> UpdateUserNameAsync(UserModel user);
    }
}
