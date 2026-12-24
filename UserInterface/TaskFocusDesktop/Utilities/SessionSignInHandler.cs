using Caliburn.Micro;
using Microsoft.Extensions.Configuration;
using System;
using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TaskFocusDesktop.EventModels;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.Utilities;

public enum SignInAgainResult { SignedIn, Refused, OtherAccount, Abandoned }

internal sealed class SessionSignInHandler(ILoggedInUserModel user, ISavedSignIn saved,
    Func<CancellationToken> currentSession, IEventAggregator events, HttpMessageHandler transport) : DelegatingHandler(transport)
{
    private APIHelper _api = null!;
    private Recovery? _recovery;
    private sealed class Recovery(CancellationToken session)
    {
        internal CancellationToken Session { get; } = session;
        internal Task<bool>? Attempt { get; set; }
        internal string? FreshBearer { get; set; }
        internal bool Ended { get; set; }
    }

    internal static APIHelper Connect(ILoggedInUserModel user, IConfiguration config, ISavedSignIn saved,
        Func<CancellationToken> currentSession, IEventAggregator events, HttpMessageHandler transport)
    {
        var handler = new SessionSignInHandler(user, saved, currentSession, events, transport);
        return handler._api = APIHelper.WithTransport(user, config, handler);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bearer = request.Headers.Authorization?.Parameter;
        var path = request.RequestUri!.AbsolutePath;
        // account posts need no sign-in, so their replies say nothing about it. APIHelper's own profile request uses the lowercase route.
        if (string.IsNullOrEmpty(bearer) || bearer != user.Token || path is "/token" or "/api/user/getcurrentuser" ||
            request.Method == HttpMethod.Post && path.StartsWith("/api/user/", StringComparison.OrdinalIgnoreCase))
            return await base.SendAsync(request, cancellationToken);

        var session = currentSession();
        if (request.Content is { } content) await content.LoadIntoBufferAsync(cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);
        // most replies skip the window's thread: only a refusal, or the first success after a renewal, changes anything
        if (response.StatusCode != HttpStatusCode.Unauthorized &&
            !(response.IsSuccessStatusCode && _recovery?.FreshBearer == bearer)) return response;
        return await Application.Current.Dispatcher.InvokeAsync(HandleReply).Task.Unwrap();

        async Task<HttpResponseMessage> HandleReply()
        {
            if (!IsCurrent(session)) return response;
            var state = _recovery is { } previous && previous.Session == session ? previous : _recovery = new(session);
            ObserveFreshReply(state, bearer, response);
            if (state.Ended || response.IsSuccessStatusCode) return response;
            if (bearer == user.Token && !await (state.Attempt is { IsCompleted: false } running
                ? running : state.Attempt = RenewAsync(state))) return response;
            if (!IsCurrent(session) || state.Ended) return response;

            var renewed = user.Token;
            request.Headers.Authorization = new("Bearer", renewed);
            response.Dispose();
            var retried = await base.SendAsync(request, cancellationToken);
            if (IsCurrent(session)) ObserveFreshReply(state, renewed, retried);
            if (retried.StatusCode != HttpStatusCode.Unauthorized || _recovery == state) return retried;
            // the person signed in again meanwhile, so this refusal is of an old sign-in too
            (bearer, response) = (renewed, retried);
            return await HandleReply();
        }
    }

    private void ObserveFreshReply(Recovery state, string bearer, HttpResponseMessage response)
    {
        if (state.FreshBearer != bearer) return;
        if (response.IsSuccessStatusCode) state.FreshBearer = null;
        else if (response.StatusCode == HttpStatusCode.Unauthorized) End(state);
    }

    private async Task<bool> RenewAsync(Recovery state)
    {
        (string Username, string Password)? credential;
        try { credential = saved.Read(); }
        catch (Exception) { credential = null; }

        AuthenticatedUser? login = null;
        try { if (credential is { } found) login = await _api.AuthenticateAsync(found.Username, found.Password); }
        catch (Exception) { return false; }
        if (!IsCurrent(state.Session)) return false;

        if (login?.AccessToken is { } token && AccountId(token) is { Length: > 0 } account && account == user.Id)
        {
            try
            {
                if (!await _api.GetLoggedInUserInfoAsync(token, () => Task.FromResult(IsCurrent(state.Session)))) return false;
                state.FreshBearer = token;
                return true;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { }
            catch (Exception) { return false; }
        }
        End(state);
        return false;
    }

    // swaps the sign-in inside the running session, so everything typed or waiting stays
    private async Task<SignInAgainResult> SignInAgainAsync(Recovery ended, string username, string password, Func<bool> isWanted)
    {
        bool CanReplace() => isWanted() && _recovery == ended && IsCurrent(ended.Session);

        var login = await _api.AuthenticateAsync(username, password);
        if (!CanReplace()) return SignInAgainResult.Abandoned;
        if (login == null) return SignInAgainResult.Refused;
        if (AccountId(login.AccessToken) != user.Id) return SignInAgainResult.OtherAccount;
        try
        {
            if (!await _api.GetLoggedInUserInfoAsync(login.AccessToken, () => Task.FromResult(CanReplace())) || !IsCurrent(ended.Session))
                return SignInAgainResult.Abandoned;
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { return SignInAgainResult.Refused; }

        _recovery = null;
        // a locker that can't be written costs the next automatic renewal, not this sign-in
        try { saved.Save(username, password); }
        catch (Exception) { }
        return SignInAgainResult.SignedIn;
    }

    private bool IsCurrent(CancellationToken session) => !session.IsCancellationRequested && currentSession() == session;

    private void End(Recovery state)
    {
        if (!IsCurrent(state.Session) || state.Ended) return;
        state.Ended = true;
        _ = events.PublishOnCurrentThreadAsync(new SignInEndedEvent(state.Session,
            (username, password, isWanted) => SignInAgainAsync(state, username, password, isWanted)));
    }

    private static string? AccountId(string? token)
    {
        if (token?.Split('.') is not { Length: 3 } segments) return null;
        try
        {
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(segments[1]));
            return payload.RootElement.TryGetProperty(ClaimTypes.NameIdentifier, out var id) ? id.GetString() : null;
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException) { return null; }
    }
}
