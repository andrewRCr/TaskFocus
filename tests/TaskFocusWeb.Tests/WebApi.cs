using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusWeb.Tests;

// one test's API: SessionApi keeps the accounts and their tasks, and signing in, its end and the demo are added here
internal sealed class WebApi
{
    // an account the app takes for a demo has an ID that starts with "demo-"
    internal const string Demo = "demo-1";
    internal const int FirstContext = 7;
    // the API's requests that these tests use; SessionApi would answer to any name
    private static readonly HashSet<string> Requests =
    [
        "POST /token", "POST /api/demo", "POST /api/user/checkuserexists", "POST /api/user/checkuseremailconfirmed",
        "GET /api/user/getcurrentuser", "GET /api/user/getcurrentusersettings",
        "PUT /api/user/updatename", "PUT /api/user/put/settings",
        "GET /api/task/getalltasksforuser", "GET /api/task/gettaskbyid/{id}", "POST /api/task/post", "PUT /api/task/put", "DELETE /api/task/delete",
        "GET /api/project/getallprojectsforuser", "GET /api/project/getprojectbyid/{id}", "POST /api/project/post",
        "GET /api/context/getallcontextsforuser", "GET /api/context/getcontextbyid/{id}"
    ];
    private readonly ConcurrentDictionary<string, string> _signIns = new();
    // SessionApi and its lists aren't safe to use from two requests at once
    private readonly SemaphoreSlim _turn = new(1, 1);

    internal WebApi()
    {
        Data = new() { UseSqlShape = true, TokenOwner = token => _signIns[token] };
        foreach (var owner in Data.Accounts.Keys) Data.Accounts[owner].User.Email = Email(owner);
        // unlike the project's ID, so that a test notices when the two are mixed up
        Data.Accounts["first"].Contexts[0].Id = FirstContext;
    }

    internal SessionApi Data { get; }
    // requests the stand-in couldn't answer; the app would only report that the service is unavailable
    internal ConcurrentQueue<string> Faults { get; } = new();

    internal static string Email(string owner) => $"{owner}@example.invalid";
    internal static string Password(string owner) => $"{owner}-Password1";

    internal async Task EndSignIns()
    {
        await _turn.WaitAsync();
        _signIns.Clear();
        _turn.Release();
    }

    internal async Task<T> Read<T>(Func<SessionApi.Account, T> read)
    {
        await _turn.WaitAsync();
        try { return read(Data.Accounts["first"]); }
        finally { _turn.Release(); }
    }

    internal async Task Answer(HttpContext context)
    {
        await _turn.WaitAsync();
        try
        {
            using var reply = await Reply(context.Request);
            context.Response.StatusCode = (int)reply.StatusCode;
            context.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
            // the server refuses even an empty body with a 204, the answer for a row that is gone
            if (reply.StatusCode != HttpStatusCode.NoContent) await reply.Content.CopyToAsync(context.Response.Body);
        }
        // a request that the closing browser cut off is no fault
        catch (Exception error) when (error is not (IOException or OperationCanceledException))
        {
            Faults.Enqueue($"{context.Request.Method} {context.Request.Path}: {error.Message}");
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
        finally { _turn.Release(); }
    }

    private async Task<HttpResponseMessage> Reply(HttpRequest request)
    {
        var path = request.Path.Value!.ToLowerInvariant();
        if (!Requests.Contains($"{request.Method} {Regex.Replace(path, @"/\d+$", "/{id}")}"))
            throw new InvalidOperationException("not one of the API's requests that these tests use");
        switch (path)
        {
            case "/token":
                var form = await request.ReadFormAsync();
                var owner = Data.Accounts.Keys.SingleOrDefault(key => Email(key) == form["username"]);
                return owner != null && form["password"] == Password(owner)
                    ? Json(new { accessToken = SignIn(owner), userName = Email(owner) })
                    : new(HttpStatusCode.BadRequest);
            case "/api/demo":
                if ((await request.ReadFromJsonAsync<DemoStart>())?.Date == null) return new(HttpStatusCode.BadRequest);
                Data.Accounts[Demo] = new(Demo);
                Data.Accounts[Demo].User.Email = Email(Demo);
                return Json(new { email = Email(Demo), password = Password(Demo) });
            case "/api/user/checkuserexists" or "/api/user/checkuseremailconfirmed":
                return Json(true);
        }

        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var bearer) || !_signIns.ContainsKey(bearer.Parameter!))
            return new(HttpStatusCode.Unauthorized);
        // SessionApi knows it by the shared library's name only
        if (path == "/api/user/put/settings")
        {
            Data.Accounts[_signIns[bearer.Parameter!]].Settings = (await request.ReadFromJsonAsync<UserSettingsModel>())!;
            return new(HttpStatusCode.OK);
        }
        using var forwarded = new HttpRequestMessage(new(request.Method), request.GetEncodedPathAndQuery());
        forwarded.Headers.Authorization = bearer;
        if (request.Headers.TryGetValue("Idempotency-Key", out var key)) forwarded.Headers.Add("Idempotency-Key", key.ToString());
        if (!HttpMethods.IsGet(request.Method)) forwarded.Content = new StreamContent(request.Body);
        return await Data.APIClient.SendAsync(forwarded);
    }

    // shaped like the API's JWT, whose claims the web app reads; each sign-in gets a different one
    private string SignIn(string owner)
    {
        var claims = new Dictionary<string, string> { [ClaimTypes.Name] = Email(owner), [ClaimTypes.NameIdentifier] = owner, ["jti"] = Guid.NewGuid().ToString() };
        var token = $"header.{Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims))}.signature";
        _signIns[token] = owner;
        return token;
    }

    private sealed record DemoStart(DateOnly? Date);

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
}
