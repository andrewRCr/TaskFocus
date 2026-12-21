using Microsoft.AspNetCore.Components.Authorization;
using System.Net;
using System.Text.Json;
using MudBlazor;
using TaskFocusUI.Library.API;
using TaskFocusWeb.Models;

namespace TaskFocusWeb.Authentication
{
    public enum SignInAgainResult { SignedIn, Refused, OtherAccount, Abandoned }

    public class AuthenticationService : IAuthenticationService
    {
        private readonly HttpClient _httpClient;
        private readonly AuthenticationStateProvider _authStateProvider;
        private readonly IConfiguration _config;

        public AuthenticationService(HttpClient httpClient,
                                     AuthenticationStateProvider authStateProvider,
                                     IConfiguration config)
        {
            _httpClient = httpClient;
            _authStateProvider = authStateProvider;
            _config = config;
        }

        public async Task<AuthenticatedUserModel?> LoginAsync(AuthenticationUserModel userToAuthenticate)
        {
            var provider = (AuthStateProvider)_authStateProvider;
            int generation = provider.BeginLogin();
            var result = await RequestTokenAsync(userToAuthenticate);
            if (result != null) await provider.NotifyUserAuthenticationAsync(result.AccessToken!, generation);

            return provider.IsCurrent(generation) ? result : null;
        }

        public async Task<SignInAgainResult> SignInAgainAsync(AuthenticationUserModel userToAuthenticate, Func<bool> canReplace)
        {
            var result = await RequestTokenAsync(userToAuthenticate);
            return result == null
                ? SignInAgainResult.Refused
                : await ((AuthStateProvider)_authStateProvider).ReplaceLoginAsync(result.AccessToken!, canReplace);
        }

        private async Task<AuthenticatedUserModel?> RequestTokenAsync(AuthenticationUserModel userToAuthenticate)
        {
            using var data = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "password"),
                new KeyValuePair<string, string>("username", userToAuthenticate.Email),
                new KeyValuePair<string, string>("password", userToAuthenticate.Password)
            });

            string apiAuthUri = _config["api"] + _config["tokenEndpoint"];
            HttpResponseMessage response;
            try
            {
                response = await ApiRequest.SendAsync(_httpClient.PostAsync(apiAuthUri, data));
            }
            catch (HttpRequestException ex) when (ex.StatusCode is
                HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return null;
            }

            using var authResult = response;
            var authContent = await authResult.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<AuthenticatedUserModel>(
                authContent,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (result != null && string.IsNullOrWhiteSpace(result.AccessToken))
            {
                throw new JsonException("Missing access token.");
            }
            return result;
        }

        internal const string RefusedMessage = "There was an error when attempting to log in. Please try again.";

        internal static (string Message, Severity Severity) DescribeFailure(Exception error) => error switch
        {
            HttpRequestException ex when AuthStateProvider.CredentialsRejected(ex) =>
                ("Your sign-in session was rejected. Please log in again.", Severity.Warning),
            HttpRequestException ex when ApiRequest.IsServiceFailure(ex) => (ApiRequest.ServiceUnavailableMessage, Severity.Warning),
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => (ApiRequest.TooManyRequestsMessage, Severity.Warning),
            _ => ("Could not complete sign-in. Please try again.", Severity.Error)
        };

        public async Task LogoutAsync()
        {
            await ((AuthStateProvider)_authStateProvider).NotifyUserLogoutAsync();
        }
    }
}
