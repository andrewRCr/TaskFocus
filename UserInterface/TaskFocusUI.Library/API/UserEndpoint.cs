using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.API
{
    public class UserEndpoint : IUserEndpoint
    {
        private readonly IAPIHelper _apiHelper;
        private readonly ILogger<UserEndpoint> _logger;

        public UserEndpoint(IAPIHelper apiHelper, ILogger<UserEndpoint> logger = null)
        {
            _apiHelper = apiHelper;
            _logger = logger;
        }

        // user data - basic CRUD
        // ====================

        public async Task<UserModel> GetUserById()
        {
            using (HttpResponseMessage response = await ApiRequest.SendAsync(_apiHelper.APIClient.GetAsync("/api/user/Admin/GetUserById")))
            {
                var result = await response.Content.ReadAsAsync<UserModel>();
                return result;
            }
        }

        public async Task<List<UserModel>> GetAllUsers()
        {
            using (HttpResponseMessage response = await ApiRequest.SendAsync(_apiHelper.APIClient.GetAsync("/api/user/Admin/GetAllUsers")))
            {
                var result = await response.Content.ReadAsAsync<List<UserModel>>();
                return result;
            }
        }

        public async Task<UserModel> GetCurrentUserData()
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.GetAsync("/api/user/GetCurrentUser")))
            {
                var result = await response.Content.ReadAsAsync<UserModel>();
                return result;
            }
        }

        public async Task CreateUser(CreateUserModel userModel)
        {
            var data = new
            {
                userModel.FirstName,
                userModel.LastName,
                userModel.Email,
                userModel.Password,
            };

            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/User/Register", data)))
            {
                _logger?.LogInformation("API: User created successfully.");
            }
        }

        public async Task UpdateName(UserModel updatedUserModel)
        {
            var data = new
            {
                updatedUserModel.Id,
                updatedUserModel.FirstName,
                updatedUserModel.LastName,
                updatedUserModel.Email,
                updatedUserModel.Roles,
                updatedUserModel.ServerLastUpdated,
                updatedUserModel.ClientLastUpdated
            };

            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PutAsJsonAsync("/api/User/UpdateName", data)))
            {
                _logger?.LogInformation($"API: User name updated to {updatedUserModel.FirstName} {updatedUserModel.LastName} successfully.");
            }
        }

        // update / confirm email
        // ====================

        public Task<bool> RequestUpdateEmail(UserModel updatedUserModel) => RequestUpdateEmail(updatedUserModel, resend: false);

        public async Task<bool> RequestUpdateEmail(UserModel updatedUserModel, bool resend)
        {
            var data = new
            {
                updatedUserModel.Id,
                updatedUserModel.FirstName,
                updatedUserModel.LastName,
                updatedUserModel.Email,
                updatedUserModel.Roles
            };

            var path = "/api/User/RequestUpdateEmail" + (resend ? "?resend=true" : "");
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PutAsJsonAsync(path, data)))
            {
                _logger?.LogInformation($"API: User RequestUpdateEmail call processed successfully.");
                return true;
            }
        }

        public async Task<bool> UsesTwoInboxEmailChangeAsync()
        {
            try
            {
                using var response = await _apiHelper.APIClient.GetAsync("/api/User/EmailChangeFlow");
                return response.StatusCode == HttpStatusCode.OK &&
                    string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
                    JsonSerializer.Deserialize<string>(await response.Content.ReadAsStringAsync()) == "two-inbox";
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                return false;
            }
        }

        public async Task ApproveEmailChangeAsync(string proof)
        {
            using var response = await SendEmailChangeProofAsync("ApproveEmailChange", proof);
        }

        public async Task<bool> CheckEmailChangeProofAsync(string proof)
        {
            using var response = await SendEmailChangeProofAsync("CheckEmailChangeProof", proof);
            return await response.Content.ReadAsAsync<bool>();
        }

        public async Task<bool> CompleteEmailChangeAsync(string proof)
        {
            using var response = await SendEmailChangeProofAsync("CompleteEmailChange", proof);
            return (await response.Content.ReadAsAsync<EmailChangeCompletion>()).MatchesSession;
        }

        private Task<HttpResponseMessage> SendEmailChangeProofAsync(string action, string proof) =>
            ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync($"/api/User/{action}", new { Proof = proof }));

        private sealed class EmailChangeCompletion
        {
            public bool MatchesSession { get; set; }
        }

        public async Task ConfirmEmail(ConfirmEmailModel confirmEmailModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/User/ConfirmEmail", confirmEmailModel)))
            {
                _logger?.LogInformation("API: User ConfirmEmail request processed successfully.");
            }
        }

        public async Task ConfirmUpdatedEmail(ConfirmUpdatedEmailModel confirmUpdatedEmailModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/User/ConfirmUpdatedEmail", confirmUpdatedEmailModel)))
            {
                _logger?.LogInformation("API: User ConfirmUpdatedEmail request processed successfully.");
            }
        }

        // update / reset password
        // ====================

        public async Task UpdatePassword(CreateUserModel updatedUserModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PutAsJsonAsync("/api/User/UpdatePassword?reportRejection=true", updatedUserModel)))
            {
                _logger?.LogInformation("API: User UpdatePassword request processed successfully.");
            }
        }

        public async Task ResetPassword(ResetPasswordModel resetPasswordModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/User/ResetPassword", resetPasswordModel)))
            {
                _logger?.LogInformation("API: User ResetPassword request processed successfully.");
            }
        }

        // account related email senders
        // ====================

        public async Task SendTestEmailToUser()
        {
            using (HttpResponseMessage response = await ApiRequest.SendAsync(_apiHelper.APIClient.GetAsync("/api/user/SendTestEmailToUser")))
            {
                _logger?.LogInformation("API: Test email sent to default dev email address.");
            }
        }

        public async Task SendEmailConfirmationLink(UserModel userModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/user/SendEmailConfirmationLink", userModel)))
            {
                _logger?.LogInformation("API: Account confirmation email sent.");
            }
        }

        public async Task SendPasswordResetEmail(UserModel userModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/user/SendPasswordResetEmail", userModel)))
            {
                _logger?.LogInformation("API: Password reset email sent.");
            }
        }

        public async Task SendPasswordChangeSuccessEmail(UserModel userModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/user/SendPasswordChangeSuccessEmail", userModel)))
            {
                _logger?.LogInformation("API: Password change notice sent.");
            }
        }

        // helper methods
        // ====================

        public async Task<bool> CheckUserExists(UserModel userModel)
        {
            if (string.IsNullOrWhiteSpace(userModel.Email)) { return false; }

            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/user/CheckUserExists", userModel)))
            {
                var result = await response.Content.ReadAsAsync<bool>();
                return result;
            }
        }

        public async Task<bool> CheckUserEmailConfirmed(UserModel userModel)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/user/CheckUserEmailConfirmed", userModel)))
            {
                var result = await response.Content.ReadAsAsync<bool>();
                return result;
            }
        }

        public async Task<bool> CheckPasswordValid(CheckPasswordModel checkPasswordModel)
        {
            if (string.IsNullOrWhiteSpace(checkPasswordModel.Email) || 
                string.IsNullOrWhiteSpace(checkPasswordModel.Password)) { return false; }

            using (HttpResponseMessage response = await ApiRequest.SendAccountAsync(_apiHelper.APIClient.PostAsJsonAsync("/api/user/CheckPasswordValid", checkPasswordModel)))
            {
                var result = await response.Content.ReadAsAsync<bool>();
                return result;
            }
        }

        // user settings CRUD
        // ====================

        public async Task<UserSettingsModel> GetCurrentUserSettings()
        {
            using (HttpResponseMessage response = await ApiRequest.SendAsync(_apiHelper.APIClient.GetAsync("/api/user/GetCurrentUserSettings")))
            {
                var result = await response.Content.ReadAsAsync<UserSettingsModel>();
                return result;
            }
        }

        public async Task UpdateUserSettings(UserSettingsModel updatedSettings)
        {
            using (HttpResponseMessage response = await ApiRequest.SendAsync(_apiHelper.APIClient.PutAsJsonAsync("/api/user/put/settings", updatedSettings)))
            {
                _logger?.LogInformation("API: User UpdateUserSettings request processed successfully.");
            }
        }
    }
}
