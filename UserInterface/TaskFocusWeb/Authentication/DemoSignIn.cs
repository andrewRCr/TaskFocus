using System.Net;
using System.Net.Http.Json;
using TaskFocusUI.Library.API;
using TaskFocusWeb.Models;

namespace TaskFocusWeb.Authentication;

// the password is kept here in memory only, never in browser storage, a URL or a log
public sealed class DemoSignIn(HttpClient http, IConfiguration config, IAuthenticationService authentication)
{
    private AuthenticationUserModel? _demo;
    private bool _signInPending;

    public HashSet<string> NoteDismissedFor { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool StartRequested { get; set; }

    public static bool IsDemo(string? accountId) => accountId?.StartsWith("demo-", StringComparison.Ordinal) == true;

    public string? PasswordFor(string? email) =>
        _demo is { } demo && string.Equals(demo.Email, email, StringComparison.OrdinalIgnoreCase) ? demo.Password : null;

    // null once signed in, empty if no longer wanted, otherwise why not
    public async Task<string?> StartAsync(Func<bool> isWanted)
    {
        // a demo whose sign-in didn't get through is signed into again, not started anew
        if (!_signInPending)
        {
            try
            {
                using var response = await ApiRequest.SendAsync(http.PostAsJsonAsync(config["api"] + "/api/demo", new { Date = DateOnly.FromDateTime(DateTime.Today) }));
                _demo = await response.Content.ReadFromJsonAsync<AuthenticationUserModel>();
            }
            catch (HttpRequestException error)
            {
                return error.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => "The demo is busy. Try again later.",
                    HttpStatusCode.NotFound => "The demo isn't available right now.",
                    HttpStatusCode.BadRequest => "Check your device's date, then try again.",
                    _ => error.Message
                };
            }
            _signInPending = true;
        }
        // the visitor left, or signed in or out meanwhile; the next click signs into this one
        if (!isWanted()) return "";
        var signedIn = await authentication.LoginAsync(_demo!);
        _signInPending = false;
        return signedIn is null ? AuthenticationService.RefusedMessage : null;
    }
}
