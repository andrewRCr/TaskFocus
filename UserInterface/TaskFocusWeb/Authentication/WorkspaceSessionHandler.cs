using Microsoft.AspNetCore.Components.WebAssembly.Http;
using System.Net;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.Services.Synchronization;

namespace TaskFocusWeb.Authentication;

internal sealed class WorkspaceSessionHandler(IServiceProvider services) : DelegatingHandler(new HttpClientHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var auth = services.GetRequiredService<AuthStateProvider>();
        var logout = services.GetRequiredService<SessionLogout>();
        var data = services.GetRequiredService<IDataService>();
        var generation = auth.Generation;
        var session = data.SessionToken;
        var path = request.RequestUri!.AbsolutePath;
        var emailChangeFlow = request.Method == HttpMethod.Get && path.Equals("/api/User/EmailChangeFlow", StringComparison.OrdinalIgnoreCase);
        if (emailChangeFlow)
            request.SetBrowserRequestOption("redirect", "manual");
        var workspaceRequest = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            && !(request.Method == HttpMethod.Post && path.StartsWith("/api/user/", StringComparison.OrdinalIgnoreCase));
        var observe = workspaceRequest && !logout.IsActive && auth.OwnsBearer(request.Headers.Authorization?.Parameter);

        // signed out in another tab: the sync goes on trying, but nothing leaves this one except the one question that needs no login
        if (workspaceRequest && !emailChangeFlow && auth.LoginDropped && request.Headers.Authorization is null)
            return new(HttpStatusCode.Unauthorized) { RequestMessage = request };

        var timeout = workspaceRequest
            ? services.GetRequiredService<IDataSyncService>().RequestHeaderTimeout : null;
        using var budget = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        if (timeout.HasValue) budget!.CancelAfter(timeout.Value);
        var response = await base.SendAsync(request, budget?.Token ?? cancellationToken);
        if (observe && response.StatusCode == HttpStatusCode.Unauthorized)
            _ = NotifyAsync();
        return response;

        async Task NotifyAsync()
        {
            await Task.Yield();
            // a refusal of a login this tab has since replaced says nothing about the current one
            if (auth.OwnsBearer(request.Headers.Authorization?.Parameter)) logout.ObserveSignInRequired(generation, session);
        }
    }
}
