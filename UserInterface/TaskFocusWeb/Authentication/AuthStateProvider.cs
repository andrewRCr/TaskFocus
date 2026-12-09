using Blazored.LocalStorage;
using Microsoft.AspNetCore.Components.Authorization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using TaskFocusUI.Library.API;

namespace TaskFocusWeb.Authentication
{
    public class AuthStateProvider : AuthenticationStateProvider
    {
        private readonly HttpClient _httpClient;
        private readonly ILocalStorageService _localStorage;
        private readonly IConfiguration _config;
        private readonly IAPIHelper _apiHelper;
        private readonly AppState _appState;
        private readonly AuthenticationState _anonymous;
        private AuthenticationState _currentState;
        private int _generation;

        public AuthStateProvider(HttpClient httpClient,
                                 ILocalStorageService localStorage,
                                 IConfiguration config,
                                 IAPIHelper apiHelper,
                                 AppState appState)
        {
            _httpClient = httpClient;
            _localStorage = localStorage;
            _config = config;
            _apiHelper = apiHelper;
            _appState = appState;
            _anonymous = new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(new ClaimsIdentity())));
            _currentState = _anonymous;
        }

        internal bool SessionRestoreFailed { get; private set; }

        internal async Task RetrySessionRestoreAsync()
        {
            int generation = _generation;
            var state = await GetAuthenticationStateAsync();
            if (IsCurrent(generation) && ReferenceEquals(state, _currentState))
                NotifyAuthenticationStateChanged(Task.FromResult(state));
        }

        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            if (_currentState != _anonymous) return _currentState;
            int generation = _generation;
            string? authTokenStorageKey = _config["authTokenStorageKey"];
            var token = authTokenStorageKey is null
                ? null
                : await _localStorage.GetItemAsync<string>(authTokenStorageKey);
            if (generation != _generation) return _currentState;
            if (string.IsNullOrWhiteSpace(token))
            {
                SessionRestoreFailed = false;
                return _anonymous;
            }

            try
            {
                var authState = await LoadAuthenticatedStateAsync(token);
                if (generation != _generation) return _currentState;
                _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("bearer", token);
                SessionRestoreFailed = false;
                return _currentState = authState;
            }
            catch (Exception) when (generation != _generation)
            {
                return _currentState;
            }
            catch (Exception ex) when (ex is FormatException or JsonException
                || ex is HttpRequestException requestError && CredentialsRejected(requestError))
            {
                SessionRestoreFailed = false;
                await ClearSessionAsync();
                if (generation == _generation) ShowSessionError("Session expired; please log in again.");
            }
            catch (HttpRequestException ex) when (ApiRequest.IsServiceFailure(ex) || ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                SessionRestoreFailed = true;
                Console.WriteLine(ex.Message);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
                SessionRestoreFailed = false;
                ShowSessionError("Could not load your profile. Please try logging in again.");
            }

            return _anonymous;
        }

        internal int BeginLogin() => ++_generation;
        internal bool IsCurrent(int generation) => generation == _generation;

        public async Task NotifyUserAuthenticationAsync(string token, int generation)
        {
            if (!IsCurrent(generation)) return;
            var authState = await LoadAuthenticatedStateAsync(token);
            if (!IsCurrent(generation)) return;
            try
            {
                if (_config["authTokenStorageKey"] is { } key)
                {
                    await _localStorage.SetItemAsync(key, token);
                }
            }
            catch
            {
                if (IsCurrent(generation)) _apiHelper.LogOutUser();
                throw;
            }

            if (!IsCurrent(generation)) return;
            _appState.CanRefresh = true;
            _currentState = authState;
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("bearer", token);
            NotifyAuthenticationStateChanged(Task.FromResult(authState));
        }

        private async Task<AuthenticationState> LoadAuthenticatedStateAsync(string token)
        {
            var identity = new ClaimsIdentity(JwtParser.ParseClaimsFromJwt(token), "jwtAuthType");
            await _apiHelper.GetLoggedInUserInfoAsync(token);
            return new AuthenticationState(new ClaimsPrincipal(identity));
        }

        internal static bool CredentialsRejected(HttpRequestException ex) =>
            ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

        private void ShowSessionError(string message)
        {
            _appState.AlertSeverity = MudBlazor.Severity.Warning;
            _appState.AlertMessage = message;
        }

        public async Task NotifyUserLogoutAsync()
        {
            int generation = ++_generation;
            _currentState = _anonymous;
            await ClearSessionAsync();
            if (IsCurrent(generation)) NotifyAuthenticationStateChanged(Task.FromResult(_anonymous));
        }

        private async Task ClearSessionAsync()
        {
            _apiHelper.LogOutUser();
            _httpClient.DefaultRequestHeaders.Authorization = null;
            string? authTokenStorageKey = _config["authTokenStorageKey"];
            if (authTokenStorageKey != null)
            {
                await _localStorage.RemoveItemAsync(authTokenStorageKey);
            }
        }
    }
}
