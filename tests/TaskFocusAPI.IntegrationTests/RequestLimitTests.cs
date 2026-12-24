using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using TaskFocusAPI.Library.Utilities;
using TaskFocusAPI.Services;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class RequestLimitTests(ApiFixture fixture)
{
    private const string Reset = "/api/user/sendpasswordresetemail";
    private const string Confirmation = "/api/user/sendemailconfirmationlink";
    private const string Exists = "/api/user/checkuserexists";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AVisitorCanAskForSoMuchMailInAll()
    {
        await using var host = Host(("MailPerVisitor", 3));
        using var client = Open(host);
        var account = await fixture.CreateUserAsync();
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Reset, account.Email!, "203.0.113.1"));
        Assert.Equal(HttpStatusCode.BadRequest, await Ask(client, Confirmation, ApiFixture.NewEmail(), "203.0.113.1"));
        Assert.Equal(HttpStatusCode.OK, await Register(client, ApiFixture.NewEmail(), "203.0.113.1"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await Register(client, ApiFixture.NewEmail(), "203.0.113.1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Ask(client, Reset, account.Email!, "203.0.113.1"));
        Assert.Equal(2, host.Emails.Messages.Count);
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Reset, account.Email!, "203.0.113.2"));
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Exists, account.Email!, "203.0.113.1"));
    }

    [Fact]
    public async Task AnAddressIsSentSoMuchMailWhoeverAsks()
    {
        await using var host = Host(("MailPerAddress", 2));
        using var client = Open(host);
        var account = await fixture.CreateUserAsync(confirmed: false);
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Reset, account.Email!, "203.0.113.1"));
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Confirmation, account.Email!.ToUpperInvariant() + " ", "203.0.113.2"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await Ask(client, Reset, account.Email! + " ", "203.0.113.3"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Ask(client, Confirmation, account.Email!, "203.0.113.4"));
        Assert.Equal(2, host.Emails.Messages.Count);
        Assert.Equal(HttpStatusCode.OK, await Register(client, ApiFixture.NewEmail(), "203.0.113.3"));
    }

    [Fact]
    public async Task AllVisitorsTogetherCanAskForSoMuchMail()
    {
        await using var host = Host(("MailOverall", 2));
        using var client = Open(host);
        Assert.Equal(HttpStatusCode.OK, await Register(client, ApiFixture.NewEmail(), "203.0.113.1"));
        Assert.Equal(HttpStatusCode.OK, await Register(client, ApiFixture.NewEmail(), "203.0.113.2"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Register(client, ApiFixture.NewEmail(), "203.0.113.3"));
        Assert.Equal(2, host.Emails.Messages.Count);
    }

    [Fact]
    public async Task AVisitorCanMakeSoManyAccountChecks()
    {
        await using var host = Host(("ChecksPerVisitor", 2));
        using var client = Open(host);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.1");
        var account = await fixture.CreateUserAsync();
        using var signedIn = await ApiFixture.RequestTokenAsync(client, account.Email!, ApiFixture.Password);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Exists, account.Email!));

        using var refused = await ApiFixture.RequestTokenAsync(client, account.Email!, ApiFixture.Password);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("too many attempts", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Exists, account.Email!, "203.0.113.2"));
        // the web takes a refusal of this one for the old way to change an address
        using var flow = await client.GetAsync("/api/user/emailchangeflow", Ct);
        Assert.Equal(HttpStatusCode.NotFound, flow.StatusCode);
        // everything behind a sign-in is left alone
        for (var i = 0; i < 4; i++)
        {
            using var tasks = await client.GetAsync("/api/task/getalltasksforuser", Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, tasks.StatusCode);
        }
    }

    [Fact]
    public void EveryAccountRequestWithoutASignInHasALimit()
    {
        var open = fixture.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.Assembly == typeof(RequestLimits).Assembly)
            .Where(endpoint => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null)
            .ToList();
        Assert.NotEmpty(open);
        Assert.Empty(open.Where(endpoint => endpoint.Metadata.GetMetadata<LimitedAttribute>() is null).Select(endpoint => endpoint.DisplayName));
    }

    [Fact]
    public async Task ConfirmationMailGoesOnlyToUnconfirmedAccounts()
    {
        await using var host = Host();
        using var client = Open(host);
        var confirmed = await fixture.CreateUserAsync();
        var waiting = await fixture.CreateUserAsync(confirmed: false);
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Confirmation, confirmed.Email!));
        Assert.Empty(host.Emails.Messages);
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Confirmation, waiting.Email!));
        Assert.Single(host.Emails.Messages);
    }

    [Fact]
    public async Task ConfirmationMailCarriesNoName()
    {
        await using var host = Host();
        using var client = Open(host);
        var waiting = await fixture.CreateUserAsync(confirmed: false);
        Assert.Equal(HttpStatusCode.OK, await Ask(client, Confirmation, waiting.Email!));
        Assert.Equal(HttpStatusCode.OK, await Register(client, ApiFixture.NewEmail()));
        Assert.Equal(2, host.Emails.Messages.Count);
        Assert.All(host.Emails.Messages, message => Assert.True(string.IsNullOrEmpty(Assert.Single(message.To.Mailboxes).Name)));
    }

    [Fact]
    public async Task ASilentMailServerIsGivenUpOn()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var watch = Stopwatch.StartNew();
        // MailKit reports it as a cancellation or as a failed handshake, depending on the step
        await Assert.ThrowsAnyAsync<Exception>(() => EmailSender.DeliverAsync(new MimeMessage(), "127.0.0.1",
            ((IPEndPoint)server.LocalEndpoint).Port, _ => Task.FromResult("key"), TimeSpan.FromSeconds(1)));
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(10));
    }

    private TaskFocusApiFactory Host(params (string Name, int Value)[] limits)
    {
        // on in App Service's .NET images
        var settings = new Dictionary<string, string?> { ["ForwardedHeaders_Enabled"] = "true" };
        foreach (var (name, value) in limits) settings[$"RequestLimits:{name}"] = value.ToString();
        return fixture.CreateFactory(settings: settings);
    }

    private static HttpClient Open(TaskFocusApiFactory host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private static Task<HttpStatusCode> Ask(HttpClient client, string path, string email, string visitor = "203.0.113.1") =>
        Post(client, path, new { Email = email, FirstName = "Visit", LastName = "example.invalid" }, visitor);

    private static Task<HttpStatusCode> Register(HttpClient client, string email, string visitor = "203.0.113.1") =>
        Post(client, "/api/user/register", new { FirstName = "Visit", LastName = "example.invalid", Email = email, Password = ApiFixture.Password }, visitor);

    private static async Task<HttpStatusCode> Post(HttpClient client, string path, object body, string visitor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Forwarded-For", visitor);
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }
}
