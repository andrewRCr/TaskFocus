using Microsoft.AspNetCore.Components.WebAssembly.Http;
using System.Net;
using TaskFocusUI.Library.Data.Services.Access;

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
        if (request.Method == HttpMethod.Get && path.Equals("/api/User/EmailChangeFlow", StringComparison.OrdinalIgnoreCase))
            request.SetBrowserRequestOption("redirect", "manual");
        var observe = !logout.IsActive && auth.OwnsBearer(request.Headers.Authorization?.Parameter)
            && path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            && !(request.Method == HttpMethod.Post && path.StartsWith("/api/user/", StringComparison.OrdinalIgnoreCase));

        var response = await base.SendAsync(request, cancellationToken);
        if (observe && response.StatusCode == HttpStatusCode.Unauthorized)
            _ = NotifyAsync();
        return response;

        async Task NotifyAsync()
        {
            await Task.Yield();
            logout.ObserveSignInRequired(generation, session);
        }
    }
}
