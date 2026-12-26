using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;

namespace TaskFocusWeb.Tests;

// serves the published web app and the API from one address, with the fallback rules of staticwebapp.config.json
internal sealed class WebServer : IAsyncDisposable
{
    // each browser context names its own API in this header, so tests that run together don't share accounts
    internal const string ApiHeader = "Test-Api";
    private static readonly PathString[] AssetFolders = ["/_framework", "/_content", "/css", "/img"];
    private static readonly string Site = Path.GetFullPath(typeof(WebServer).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(entry => entry.Key == "PublishedSite").Value!);

    private readonly ConcurrentDictionary<string, WebApi> _apis = new();
    private readonly WebApplication _app;

    private WebServer()
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.Use(AnswerApi);
        _app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(Site), ServeUnknownFileTypes = true });
        _app.Run(AnswerPage);
    }

    internal string Address => _app.Urls.Single();

    internal static async Task<WebServer> Start()
    {
        if (!File.Exists(Path.Combine(Site, "index.html")))
            throw new InvalidOperationException("The web app isn't published. Run scripts/check.sh web-tests.");
        var server = new WebServer();
        await server._app.StartAsync();
        return server;
    }

    internal string Add(WebApi api)
    {
        var id = Guid.NewGuid().ToString("N");
        _apis[id] = api;
        return id;
    }

    private Task AnswerApi(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path;
        if (path == "/appsettings.json")
            return context.Response.WriteAsJsonAsync(new { api = Address, tokenEndpoint = "/token", authTokenStorageKey = "authToken" });
        return path == "/token" || path.StartsWithSegments("/api")
            ? _apis[context.Request.Headers[ApiHeader].ToString()].Answer(context)
            : next(context);
    }

    private static Task AnswerPage(HttpContext context)
    {
        if (AssetFolders.Any(folder => context.Request.Path.StartsWithSegments(folder)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        context.Response.ContentType = "text/html";
        return context.Response.SendFileAsync(Path.Combine(Site, "index.html"));
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
