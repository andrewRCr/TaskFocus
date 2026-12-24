using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed partial class DemoTests(ApiFixture fixture)
{
    private const string Demo = "/api/demo";
    private const string Profile = "/api/user/getcurrentuser";
    private const string Tasks = "/api/task/getalltasksforuser";
    private const string Contexts = "/api/context/getallcontextsforuser";
    private const string Projects = "/api/project/getallprojectsforuser";
    private const string Change = "/api/user/requestupdateemail";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Purpose", "CompatibilityControl")]
    public async Task BothSwitchesAreRequired(bool demo, bool signIn)
    {
        var settings = Settings(signIn);
        if (!demo) settings.Remove("Demo:Enabled");
        await using var host = fixture.CreateFactory(settings: settings);
        using var client = Open(host);
        await Expect(Post(client, Today), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task StartRefusesADateMoreThanOneDayAway()
    {
        await using var host = fixture.CreateFactory(settings: Settings());
        using var client = Open(host);
        await Expect(Post(client, Today.AddDays(-2)), HttpStatusCode.BadRequest);
        await Expect(Post(client, Today.AddDays(2)), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(10, 31)]
    [InlineData(12, 31)]
    public async Task NewAccountSignsInWithTheSampleWorkspace(int month, int day)
    {
        var date = new DateOnly(2026, month, day);
        var clock = new DemoClock { Now = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) };
        await using var factory = fixture.CreateFactory(settings: Settings());
        await using var host = WithClock(factory, clock);
        using var client = Open(host);
        using var response = await Post(client, date);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var credentials = (await response.Content.ReadFromJsonAsync<Credentials>(Ct))!;
        Assert.EndsWith("@demo.invalid", credentials.Email);
        Assert.Matches("[A-Z]", credentials.Password);
        Assert.Matches("[a-z]", credentials.Password);
        Assert.Matches("[0-9]", credentials.Password);
        Assert.Matches("[^A-Za-z0-9]", credentials.Password);

        clock.Now = null;
        await SignIn(client, credentials);
        var profile = (await client.GetFromJsonAsync<UserModel>(Profile, Ct))!;
        var account = (await fixture.FindIdentityUserAsync(profile.Id))!;
        Assert.True(account.EmailConfirmed);
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Equal(["User"], await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().GetRolesAsync(account));
        Assert.Equal(credentials.Email, profile.Email);
        Assert.NotNull(await client.GetFromJsonAsync<UserSettingsModel>("/api/user/getcurrentusersettings", Ct));

        var root = host.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        using var seed = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "demo-seed.json"), Ct));
        var contexts = (await client.GetFromJsonAsync<List<ContextModel>>(Contexts, Ct))!.OrderBy(x => x.OrderIndex).ToArray();
        var projects = (await client.GetFromJsonAsync<List<ProjectModel>>(Projects, Ct))!.OrderBy(x => x.OrderIndex).ToArray();
        Assert.Equal(7, contexts.Length);
        Assert.Equal(7, projects.Length);
        var contextIds = seed.RootElement.GetProperty("contexts").EnumerateArray().Select((item, index) =>
        {
            Assert.Equal((item.GetProperty("name").GetString(), index), (contexts[index].ContextName, contexts[index].OrderIndex));
            return (item.GetProperty("key").GetString()!, contexts[index].Id);
        }).ToDictionary(entry => entry.Item1, entry => entry.Id);
        var projectIds = seed.RootElement.GetProperty("projects").EnumerateArray().Select((item, index) =>
        {
            Assert.Equal((item.GetProperty("name").GetString(), index), (projects[index].ProjectName, projects[index].OrderIndex));
            return (item.GetProperty("key").GetString()!, projects[index].Id);
        }).ToDictionary(entry => entry.Item1, entry => entry.Id);
        var tasks = (await client.GetFromJsonAsync<List<TaskModel>>(Tasks, Ct))!.ToDictionary(task => task.TaskName);
        Assert.Equal(30, tasks.Count);
        foreach (var item in seed.RootElement.GetProperty("tasks").EnumerateArray())
        {
            var task = tasks[item.GetProperty("title").GetString()!];
            var completed = item.TryGetProperty("completedDays", out var days)
                ? date.AddDays(days.GetInt32()).ToDateTime(TimeOnly.MinValue) : (DateTime?)null;
            var due = item.TryGetProperty("dueDays", out days)
                ? date.AddDays(days.GetInt32()).ToDateTime(TimeOnly.MinValue) : (DateTime?)null;
            Assert.Equal((completed.HasValue, completed, due, item.GetProperty("starred").GetBoolean(), false),
                (task.Completed, task.DateCompleted, task.DueDate, task.Starred, task.CleanedUp));
            Assert.Equal(item.TryGetProperty("context", out var context) ? contextIds[context.GetString()!] : null, task.ContextId);
            Assert.Equal(item.TryGetProperty("project", out var project) ? projectIds[project.GetString()!] : null, task.ProjectId);
            Assert.Equal((Rank("inboxRank"), Rank("todayRank"), Rank("contextRank"), Rank("projectRank")),
                (task.InboxIndex, task.TodayIndex, task.ContextIndex, task.ProjectIndex));

            int? Rank(string key) => item.TryGetProperty(key, out var value) ? value.GetInt32() : null;
        }
    }

    [Fact]
    public async Task WorkspaceListsBelongToTheSignedInAccount()
    {
        await using var host = fixture.CreateFactory(settings: Settings());
        using var first = Open(host);
        using var second = Open(host);
        using var real = Open(host);
        await SignIn(first, await Start(first));
        await SignIn(second, await Start(second));
        var account = await fixture.CreateUserAsync();
        await SignIn(real, new Credentials(account.Email!, ApiFixture.Password));
        await Expect(WriteTask(real), HttpStatusCode.OK);
        var realTask = Assert.Single((await real.GetFromJsonAsync<List<TaskModel>>(Tasks, Ct))!);
        await CompareLists<TaskModel>(Tasks, task => task.Id, 30);
        await CompareLists<ContextModel>(Contexts, context => context.Id, 7);
        await CompareLists<ProjectModel>(Projects, project => project.Id, 7);
        await Expect(first.GetAsync($"/api/task/gettaskbyid/{realTask.Id}", Ct), HttpStatusCode.NoContent);
        Assert.Empty((await real.GetFromJsonAsync<List<ContextModel>>(Contexts, Ct))!);
        Assert.Empty((await real.GetFromJsonAsync<List<ProjectModel>>(Projects, Ct))!);

        async Task CompareLists<T>(string route, Func<T, int?> id, int count)
        {
            var own = (await first.GetFromJsonAsync<List<T>>(route, Ct))!;
            var other = (await second.GetFromJsonAsync<List<T>>(route, Ct))!;
            Assert.Equal(count, own.Count);
            Assert.Equal(count, other.Count);
            Assert.Empty(own.Select(id).Intersect(other.Select(id)));
        }
    }

    [Fact]
    public async Task KestrelLimitsDemoBodiesAndAcceptsTheSameRealAccountBody()
    {
        await using var host = fixture.CreateFactory(settings: Settings());
        host.UseKestrel(0);
        var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new Uri(Assert.Single(addresses.Addresses)),
            Timeout = TimeSpan.FromSeconds(15)
        };
        var account = await fixture.CreateUserAsync();
        var demo = await CreateFixtureDemo();
        var task = new TaskModel { TaskName = new string('山', 11_000), InboxIndex = 0,
            ClientLastUpdated = DateTimeOffset.UtcNow, ServerLastUpdated = DateTimeOffset.UtcNow };
        using var body = JsonContent.Create(task);
        Assert.True((await body.ReadAsByteArrayAsync(Ct)).Length > 64 * 1024);
        await SignIn(client, new Credentials(demo.Email!, ApiFixture.Password));
        await Expect(client.PostAsync("/api/task/post", body, Ct), HttpStatusCode.RequestEntityTooLarge);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = demo.Email!, ["password"] = ApiFixture.Password, ["padding"] = new string('x', 70_000)
        });
        await Expect(client.PostAsync("/token", form, Ct), HttpStatusCode.BadRequest);
        await SignIn(client, new Credentials(account.Email!, ApiFixture.Password));
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/task/post", task, Ct), HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReservedAddressMailIsDroppedInEitherFlow(bool signIn)
    {
        await using var host = fixture.CreateFactory(settings: Settings(signIn));
        using var client = Open(host);
        var reserved = await fixture.CreateUserAsync(email: $"sample-{Guid.NewGuid():N}@DeMo.InVaLiD");
        await SignIn(client, new Credentials(reserved.Email!, ApiFixture.Password));
        var other = new { reserved.Id, Email = $"sample-{Guid.NewGuid():N}@DeMo.InVaLiD" };
        await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change, other, Ct), HttpStatusCode.OK);
        var recipient = new { reserved.Email };
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/user/sendpasswordresetemail", recipient, Ct), HttpStatusCode.OK);
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/user/sendemailconfirmationlink", recipient, Ct), HttpStatusCode.OK);
        Assert.Empty(host.Emails.Messages);
        var real = await fixture.CreateUserAsync();
        await SignIn(client, new Credentials(real.Email!, ApiFixture.Password));
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/user/sendpasswordresetemail", new { real.Email }, Ct), HttpStatusCode.OK);
        await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change, new { real.Id, Email = ApiFixture.NewEmail() }, Ct), HttpStatusCode.OK);
        Assert.Equal(2, host.Emails.Messages.Count);
    }

    private static Dictionary<string, string?> Settings(bool signIn = true) => new()
    {
        ["Demo:Enabled"] = "true",
        // on in App Service's .NET images
        ["ForwardedHeaders_Enabled"] = "true",
        ["SignIn:Enabled"] = signIn.ToString(),
        ["SessionValidation:ActiveKeyId"] = "fixture-demo",
        ["SessionValidation:Keys:fixture-demo:Version"] = "demo-version",
        ["SessionValidation:KeyMaterial:demo-version"] = "fixture-demo-signing-material-with-32-bytes"
    };

    private static WebApplicationFactory<Program> WithClock(TaskFocusApiFactory host, DemoClock clock) =>
        host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<AccountTestLogs>();
            services.AddSingleton<ILoggerProvider>(provider => provider.GetRequiredService<AccountTestLogs>());
        }));

    private static HttpClient Open(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static async Task<Credentials> Start(HttpClient client)
    {
        using var response = await Post(client, Today);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Credentials>(Ct))!;
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, DateOnly date, string? forwarded = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Demo) { Content = JsonContent.Create(new { Date = date }) };
        if (forwarded is not null) request.Headers.Add("X-Forwarded-For", forwarded);
        return await client.SendAsync(request, Ct);
    }

    private static async Task SignIn(HttpClient client, Credentials credentials)
    {
        using var response = await ApiFixture.RequestTokenAsync(client, credentials.Email, credentials.Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = (await response.Content.ReadFromJsonAsync<ApiFixture.TokenResponse>(Ct))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
    }

    private static async Task Expect(Task<HttpResponseMessage> operation, HttpStatusCode status)
    {
        using var response = await operation;
        Assert.Equal(status, response.StatusCode);
    }

    private sealed record Credentials(string Email, string Password);

    private static string DemoId(DateTimeOffset start) =>
        $"demo-{start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";

    private sealed class DemoClock : TimeProvider
    {
        private readonly TaskCompletionSource<Action> _tick = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DateTimeOffset? Now { get; set; }
        internal ConcurrentQueue<TimeSpan> Waits { get; } = new();
        public override DateTimeOffset GetUtcNow() => Now ?? base.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // the clean-up is the only one here that repeats
            if (period == Timeout.InfiniteTimeSpan) return base.CreateTimer(callback, state, dueTime, period);
            Waits.Enqueue(dueTime);
            _tick.SetResult(() => callback(state));
            return new HeldTimer(Waits);
        }

        private sealed class HeldTimer(ConcurrentQueue<TimeSpan> waits) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                waits.Enqueue(dueTime);
                return true;
            }

            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        internal async Task Tick() => (await _tick.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct))();
    }
}
