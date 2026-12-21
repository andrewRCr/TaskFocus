using TaskFocusWeb.Models;

namespace TaskFocusWeb.Authentication
{
    public interface IAuthenticationService
    {
        Task<AuthenticatedUserModel?> LoginAsync(AuthenticationUserModel userToAuthenticate);
        Task<SignInAgainResult> SignInAgainAsync(AuthenticationUserModel userToAuthenticate, Func<bool> canReplace);
        Task LogoutAsync();
    }
}