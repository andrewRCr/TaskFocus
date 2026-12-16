using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public interface IUserData
    {
        void CreateUser(UserModel user);
        void EnsureProfile(string id, string firstName, string lastName, string email);
        Task<bool> ProjectEmailAsync(string id, string email, long revision, CancellationToken ct);
        List<UserModel> GetUserById(string id);
        UserSettingsModel GetUserSettingsById(string id);
        bool UpdateSettingsData(UserSettingsModel frontEndSettings, string userId);
        void UpdateUser(UserModel user);
        bool UpdateUserName(UserModel user);
    }
}
