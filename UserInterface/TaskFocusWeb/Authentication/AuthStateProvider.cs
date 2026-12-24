using Microsoft.JSInterop;
using Microsoft.AspNetCore.Components.Authorization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Models;

namespace TaskFocusWeb.Authentication
{
    public class AuthStateProvider : AuthenticationStateProvider
    {
        private readonly HttpClient _httpClient;
        private readonly IJSRuntime _browser;
        private readonly IConfiguration _config;
        private readonly APIHelper _apiHelper;
        private readonly AppState _appState;
        private readonly AuthenticationState _anonymous;
        private AuthenticationState _currentState;
        private int _generation;
        private Login? _login;
        private Task<AuthenticationState>? _restore;
        private sealed record Login(string? Id, string Token);
        private string StorageKey => _config["authTokenStorageKey"] ?? "authToken";

        public AuthStateProvider(HttpClient httpClient,
                                 IJSRuntime browser,
                                 IConfiguration config,
                                 APIHelper apiHelper,
                                 AppState appState)
        {
            _httpClient = httpClient;
            _browser = browser;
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
            _restore = null;
            var state = await GetAuthenticationStateAsync();
            if (IsCurrent(generation) && ReferenceEquals(state, _currentState))
                NotifyAuthenticationStateChanged(Task.FromResult(state));
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            _currentState != _anonymous ? Task.FromResult(_currentState) : _restore ??= RestoreAsync();

        private async Task<AuthenticationState> RestoreAsync()
        {
            int generation = _generation;
            Login? saved = null;
            string? account = null;
            try
            {
                saved = await _browser.InvokeAsync<Login?>("taskFocus.readLogin", StorageKey);
                if (!IsCurrent(generation)) return _currentState;
                SessionRestoreFailed = false;
                if (saved is null) return _currentState;
                var login = saved.Id is null ? NewLogin(saved.Token) : saved;
                var authState = ParseState(login.Token);
                account = AccountId(authState);
                if (!await _apiHelper.GetLoggedInUserInfoAsync(login.Token,
                    () => AcceptLoginAsync(generation, login, saved, write: saved.Id is null)))
                    return _currentState;
                _login = login;
                _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("bearer", login.Token);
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
                if (saved != null) await StoreAsync(null, saved);
                if (generation == _generation) ShowSessionError(DemoAccount.IsDemo(account) ? "The demo has ended." : "Session expired; please log in again.");
            }
            catch (HttpRequestException ex) when (ApiRequest.IsServiceFailure(ex) || ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                SessionRestoreFailed = true;
            }
            catch (Exception)
            {
                SessionRestoreFailed = false;
                ShowSessionError("Could not load your profile. Please try logging in again.");
            }

            return _anonymous;
        }

        internal int Generation => _generation;
        internal int BeginLogin() => ++_generation;
        internal bool IsCurrent(int generation) => generation == _generation;
        internal bool OwnsBearer(string? token) => token != null && token == _login?.Token;

        public async Task NotifyUserAuthenticationAsync(string token, int generation)
        {
            if (!IsCurrent(generation)) return;
            var login = NewLogin(token);
            var authState = ParseState(token);
            if (!await _apiHelper.GetLoggedInUserInfoAsync(token, () => AcceptLoginAsync(generation, login))) return;

            _login = login;
            _appState.CanRefresh = true;
            _currentState = authState;
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("bearer", token);
            NotifyAuthenticationStateChanged(Task.FromResult(authState));
        }

        // swaps the credentials inside the running session, so the workspace and its unsent changes stay
        internal async Task<SignInAgainResult> ReplaceLoginAsync(string token, Func<bool> canReplace)
        {
            int generation = _generation;
            var previous = _login;
            var login = NewLogin(token);
            var authState = ParseState(token);
            if (!canReplace()) return SignInAgainResult.Abandoned;
            if (AccountId(authState) is not { Length: > 0 } account || account != AccountId(_currentState))
                return SignInAgainResult.OtherAccount;
            if (!await _apiHelper.GetLoggedInUserInfoAsync(token, () => Task.FromResult(canReplace())) || !IsCurrent(generation))
                return SignInAgainResult.Abandoned;

            _login = login;
            _currentState = authState;
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("bearer", token);
            NotifyAuthenticationStateChanged(Task.FromResult(authState));
            // stored last, so a sign-out from here on clears the new login. another tab may have stored its own
            await StoreAsync(login, previous);
            return SignInAgainResult.SignedIn;
        }

        private static string? AccountId(AuthenticationState state) => state.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        private async Task<bool> AcceptLoginAsync(int generation, Login login, Login? expected = null, bool write = true)
        {
            if (!IsCurrent(generation) || !write) return IsCurrent(generation);
            if (!await StoreAsync(login, expected)) return false;
            if (IsCurrent(generation)) return true;
            await StoreAsync(null, login);
            return false;
        }

        private static Login NewLogin(string token) => new(Guid.NewGuid().ToString(), token);

        private static AuthenticationState ParseState(string token) =>
            new(new ClaimsPrincipal(new ClaimsIdentity(JwtParser.ParseClaimsFromJwt(token), "jwtAuthType")));

        private ValueTask<bool> StoreAsync(Login? login, Login? expected = null) =>
            _browser.InvokeAsync<bool>("taskFocus.writeLogin", StorageKey, login, expected);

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
            var login = _login;
            _login = null;
            _currentState = _anonymous;
            _restore = Task.FromResult(_anonymous);
            _apiHelper.LogOutUser();
            _httpClient.DefaultRequestHeaders.Authorization = null;
            if (login != null) await StoreAsync(null, login);
            if (IsCurrent(generation)) NotifyAuthenticationStateChanged(Task.FromResult(_anonymous));
        }
    }
}
