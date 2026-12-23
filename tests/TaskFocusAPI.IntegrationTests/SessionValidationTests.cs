using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaskFocusAPI.Data;
using TaskFocusAPI.Models;
using ClientModels = TaskFocusUI.Library.Models;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class SessionValidationTests(ApiFixture fixture)
{
    private const string Profile = "/api/user/getcurrentuser";
    private const string Tasks = "/api/task/GetAllTasksForUser";
    private const string TaskWrite = "/api/task/post";
    private const string Admin = AdminOnlyController.Address;
    private const string SecondAdmin = AdminOnlyController.SecondAddress;
    private const string NextPassword = "Next-fixture-password!123";
    private const string OldSecret = "fixture-old-signing-material-with-32-bytes";
    private const string NewSecret = "fixture-new-signing-material-with-32-bytes";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HostsWithTheSameRingAcceptBothIssuers()
    {
        var user = await fixture.CreateUserAsync();
        var oldSettings = Ring("old");
        var newSettings = Ring("new");
        oldSettings["JwtSecurityKey"] = OldSecret;
        newSettings["JwtSecurityKey"] = NewSecret;
        await using var oldHost = fixture.CreateFactory(settings: oldSettings);
        await using var newHost = fixture.CreateFactory(settings: newSettings);
        using var previous = Open(oldHost);
        using var current = Open(newHost);
        var oldToken = await SignIn(previous, user);
        var newToken = await SignIn(current, user);

        await ExpectGet(previous, Profile, HttpStatusCode.OK);
        await ExpectGet(current, Profile, HttpStatusCode.OK);
        Authenticate(previous, newToken.RawData);
        Authenticate(current, oldToken.RawData);
        await ExpectGet(previous, Profile, HttpStatusCode.OK);
        await ExpectGet(current, Profile, HttpStatusCode.OK);
        Assert.Equal("old", oldToken.Header.Kid);
        Assert.Equal("new", newToken.Header.Kid);
    }

    [Fact]
    public async Task RestartUsesTheConfiguredVersion()
    {
        var user = await fixture.CreateUserAsync();
        var settings = Ring("old");
        settings["JwtSecurityKey"] = OldSecret;
        string token;
        await using (var original = fixture.CreateFactory(settings: settings))
        {
            using var client = Open(original);
            token = (await SignIn(client, user)).RawData;
        }

        settings["JwtSecurityKey"] = NewSecret;
        await using var restarted = fixture.CreateFactory(settings: settings);
        using var after = Open(restarted);
        Authenticate(after, token);
        await ExpectGet(after, Profile, HttpStatusCode.OK);
        Assert.Equal("old", (await SignIn(after, user)).Header.Kid);
        await ExpectGet(after, "/ready", HttpStatusCode.OK);
    }

    [Fact]
    public async Task AnIssuerOutsideTheAcceptedKeyIdsIsRefused()
    {
        var user = await fixture.CreateUserAsync();
        var other = Ring("different-id");
        other.Remove("SessionValidation:Keys:old:Version");
        other["SessionValidation:Keys:different-id:Version"] = "old-version";
        await using var otherHost = fixture.CreateFactory(settings: other);
        await using var host = fixture.CreateFactory(settings: Ring("old"));
        using var issuer = Open(otherHost);
        using var validator = Open(host);
        Authenticate(validator, (await SignIn(issuer, user)).RawData);
        await ExpectGet(validator, Profile, HttpStatusCode.Unauthorized);
        await SignIn(validator, user);
        await ExpectGet(validator, Profile, HttpStatusCode.OK);
    }

    [Fact]
    public async Task KeyRetiresAtTheCutoffWithoutRestart()
    {
        var user = await fixture.CreateUserAsync();
        var clock = new TestClock();
        var cutoff = clock.GetUtcNow().AddMinutes(1);
        var settings = Ring("new");
        settings["SessionValidation:Keys:old:RetiresUtc"] = cutoff.ToString("O");
        await using var previousHost = fixture.CreateFactory(settings: Ring("old"));
        await using var host = fixture.CreateFactory(settings: settings);
        await using var timedHost = host.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var previous = Open(previousHost);
        using var validator = Open(timedHost);
        Authenticate(validator, (await SignIn(previous, user)).RawData);

        clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        await ExpectGet(validator, Profile, HttpStatusCode.OK);
        clock.Advance(TimeSpan.FromTicks(1));
        await ExpectGet(validator, Profile, HttpStatusCode.Unauthorized);
        await SignIn(validator, user);
        await ExpectGet(validator, Profile, HttpStatusCode.OK);
    }

    [Fact]
    public async Task UnavailableKeySetKeepsLivenessAndBlocksWritesUntilRecovery()
    {
        var user = await fixture.CreateUserAsync();
        var clock = new SigningKeyTestClock();
        var settings = Ring("old");
        settings["SessionValidation:KeyMaterial:old-version"] = null;
        await using var healthy = fixture.CreateFactory(settings: Ring("old"));
        using var sender = Open(healthy);
        var jwt = await SignIn(sender, user);
        await using var unavailable = fixture.CreateFactory(settings: settings);
        await using var timed = unavailable.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var blocked = Open(timed);
        Authenticate(blocked, jwt.RawData);

        await ExpectGet(blocked, "/health", HttpStatusCode.OK);
        using var refused = await WriteTask(blocked, user.Id);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        using var login = await ApiFixture.RequestTokenAsync(blocked, user.Email!, ApiFixture.Password);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);
        Assert.Empty((await sender.GetFromJsonAsync<List<ClientModels.TaskModel>>(Tasks, Ct))!);
        await ExpectGet(blocked, "/ready", HttpStatusCode.ServiceUnavailable);

        timed.Services.GetRequiredService<IConfiguration>()["SessionValidation:KeyMaterial:old-version"] = OldSecret;
        await ExpectGet(blocked, Profile, HttpStatusCode.ServiceUnavailable);
        await clock.FireRetry();
        await SigningKeyAvailabilityTests.KeyWorker(timed).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await ExpectGet(blocked, "/ready", HttpStatusCode.OK);
        await ExpectGet(blocked, Profile, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("ActiveKeyId", "unknown")]
    [InlineData("Keys:old:RetiresUtc", "2026-12-31T00:00:00.0000000+00:00")]
    [InlineData("Keys:new:RetiresUtc", "2026-12-31")]
    [InlineData("Keys:third:Version", "third-version")]
    public async Task InvalidRingConfigurationIsRefusedAtBoot(string setting, string value)
    {
        var settings = Ring("old");
        settings[$"SessionValidation:{setting}"] = value;
        await using var factory = fixture.CreateFactory(settings: settings);
        Assert.Throws<InvalidOperationException>(() => Open(factory));
    }

    [Fact]
    public async Task ReadinessRequiresUsableKeyMaterial()
    {
        var settings = Ring("old");
        settings["SessionValidation:KeyMaterial:new-version"] = new string('é', 15) + "a";
        await using var factory = fixture.CreateFactory(settings: settings);
        using var client = Open(factory);
        await ExpectGet(client, "/health", HttpStatusCode.OK);
        await ExpectGet(client, "/ready", HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task PreActivationSessionRequiresFreshSignIn()
    {
        var user = await fixture.CreateUserAsync();
        var settings = Ring("old");
        settings["SignIn:Enabled"] = "false";
        settings["JwtSecurityKey"] = OldSecret;
        await using var oldHost = fixture.CreateFactory(settings: settings);
        using var before = Open(oldHost);
        var previous = await SignIn(before, user);
        var active = Ring("old");
        active["JwtSecurityKey"] = OldSecret;
        await using var newHost = fixture.CreateFactory(settings: active);
        using var after = Open(newHost);
        Authenticate(after, previous.RawData);
        await ExpectGet(after, Profile, HttpStatusCode.Unauthorized);
        await SignIn(after, user);
        await ExpectGet(after, Profile, HttpStatusCode.OK);
    }

    [Fact]
    public async Task UnavailableCredentialStoreDoesNotAdmitTaskWrite()
    {
        var user = await fixture.CreateUserAsync();
        await using var healthy = fixture.CreateFactory(settings: Ring("old"));
        using var sender = Open(healthy);
        var jwt = await SignIn(sender, user);
        await using var sql = fixture.CreateDataConnection();
        var connection = new SqlConnectionStringBuilder(sql.ConnectionString)
        {
            InitialCatalog = "TaskFocusApiAuthDb",
            Password = "incorrect-fixture-password",
            Pooling = false
        };
        var settings = Ring("old");
        settings["ConnectionStrings:DefaultConnection"] = connection.ConnectionString;
        await using var unavailable = fixture.CreateFactory(settings: settings);
        using var blocked = Open(unavailable);
        Authenticate(blocked, jwt.RawData);

        using var refused = await WriteTask(blocked, user.Id);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
        using var login = await ApiFixture.RequestTokenAsync(blocked, user.Email!, ApiFixture.Password);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);
        Assert.Empty((await sender.GetFromJsonAsync<List<ClientModels.TaskModel>>(Tasks, Ct))!);
    }

    [Theory]
    [InlineData(Tasks)]
    [InlineData(Admin)]
    [InlineData(SecondAdmin)]
    public async Task PasswordResetEndsTheSession(string route)
    {
        var user = await fixture.CreateUserAsync();
        await SetAdmin(user.Id, true);
        await using var host = fixture.CreateFactory(settings: Ring("old"));
        using var client = Open(host);
        await SignIn(client, user);
        await ExpectGet(client, route, HttpStatusCode.OK);

        var reset = new ResetPasswordModel { Email = user.Email!, Password = NextPassword, ConfirmPassword = NextPassword };
        using var link = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/User/SendPasswordResetEmail",
            new { user.Email }, Ct);
        link.EnsureSuccessStatusCode();
        reset.Token = host.Tokens.GeneratedTokens[user.Email!];
        using var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/User/ResetPassword", reset, Ct);
        response.EnsureSuccessStatusCode();

        await ExpectGet(client, route, HttpStatusCode.Unauthorized);
        await SignIn(client, user, NextPassword);
        await ExpectGet(client, route, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(Tasks)]
    [InlineData(Admin)]
    [InlineData(SecondAdmin)]
    public async Task RemovingAnAccountRoleEndsTheSession(string route)
    {
        var user = await fixture.CreateUserAsync();
        await SetAdmin(user.Id, true);
        await using var host = fixture.CreateFactory(settings: Ring("old"));
        using var client = Open(host);
        await SignIn(client, user);
        await ExpectGet(client, route, HttpStatusCode.OK);

        await SetAdmin(user.Id, false, rotateStamp: false);
        await ExpectGet(client, route, HttpStatusCode.Unauthorized);
        var fresh = await SignIn(client, user);
        Assert.Equal(["User"], fresh.Claims.Where(claim => claim.Type == ClaimTypes.Role).Select(claim => claim.Value));
        await ExpectGet(client, route, route == Tasks ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RegrantAllowsFreshSignInWithCurrentRoles()
    {
        var user = await fixture.CreateUserAsync();
        await SetAdmin(user.Id, true);
        await using var host = fixture.CreateFactory(settings: Ring("old"));
        using var client = Open(host);
        var previous = await SignIn(client, user);
        await SetAdmin(user.Id, false);
        var ordinary = await SignIn(client, user);
        await ExpectGet(client, Admin, HttpStatusCode.Forbidden);
        await SetAdmin(user.Id, true);

        Authenticate(client, previous.RawData);
        await ExpectGet(client, Admin, HttpStatusCode.Unauthorized);
        await ExpectGet(client, SecondAdmin, HttpStatusCode.Unauthorized);
        Authenticate(client, ordinary.RawData);
        await ExpectGet(client, Tasks, HttpStatusCode.Unauthorized);
        var fresh = await SignIn(client, user);
        Assert.Contains(fresh.Claims, claim => claim.Type == ClaimTypes.Role && claim.Value == "Admin");
        await ExpectGet(client, Admin, HttpStatusCode.OK);
        await ExpectGet(client, SecondAdmin, HttpStatusCode.OK);
    }

    [Fact]
    public async Task SignInInitializesAHistoricalStamp()
    {
        var user = await fixture.CreateUserAsync();
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var saved = await db.Users.FindAsync([user.Id], Ct);
            saved!.SecurityStamp = null;
            await db.SaveChangesAsync(Ct);
        }
        await using var host = fixture.CreateFactory(settings: Ring("old"));
        using var client = Open(host);
        var jwt = await SignIn(client, user);
        var stamp = (await fixture.FindIdentityUserAsync(user.Id))!.SecurityStamp;
        Assert.False(string.IsNullOrWhiteSpace(stamp));
        Assert.NotEqual(stamp, Assert.Single(jwt.Claims, claim => claim.Type == "credential_version").Value);
        await ExpectGet(client, Profile, HttpStatusCode.OK);
    }

    // compatibility controls use the login widget, profile and task wire shapes shared by these tags
    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("v1.0.1")]
    [InlineData("v1.0.2")]
    public Task ReleasedDesktopCompatibilityControl(string tag) => ReleasedDesktopRoundTrip(tag, enforcing: false);

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("v1.0.1")]
    [InlineData("v1.0.2")]
    public Task ReleasedDesktopFreshSignInUsesTheConfiguredSigner(string tag) => ReleasedDesktopRoundTrip(tag, enforcing: true);

    private async Task ReleasedDesktopRoundTrip(string tag, bool enforcing)
    {
        var user = await fixture.CreateUserAsync();
        var settings = Ring("old");
        if (!enforcing) settings.Remove("SignIn:Enabled");
        await using var host = fixture.CreateFactory(settings: settings);
        using var client = Open(host);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var jwt = await SignIn(client, user);
        var signedInBy = DateTime.UtcNow;
        var profile = await client.GetFromJsonAsync<ClientModels.LoggedInUserModel>(Profile, Ct);
        Assert.Equal(user.Id, profile!.Id);
        Assert.Equal(user.Email, profile.Email);
        using var written = await WriteTask(client, user.Id, $"Task from {tag}");
        written.EnsureSuccessStatusCode();
        var created = await written.Content.ReadFromJsonAsync<ClientModels.TaskModel>(Ct);
        Assert.NotNull(created?.Id);
        var tasks = await client.GetFromJsonAsync<List<ClientModels.TaskModel>>(Tasks, Ct);
        var listed = Assert.Single(tasks!);
        Assert.Equal(created.Id, listed.Id);
        Assert.Equal($"Task from {tag}", listed.TaskName);
        if (enforcing)
            Assert.Equal(TimeSpan.FromDays(1), jwt.ValidTo - jwt.ValidFrom);
        else
            AssertLegacyLifetime(jwt, signedInBy, TimeZoneInfo.Local);
        Assert.Equal(enforcing ? "old" : null, jwt.Header.Kid);
        Assert.Equal(enforcing, jwt.Claims.Any(claim => claim.Type == "credential_version"));
    }

    [Theory]
    [InlineData(3, 7, 23)]
    [InlineData(10, 31, 25)]
    public void LegacyLifetimeSpansCentralDaylightSavingChanges(int month, int day, int hours)
    {
        var issued = new DateTime(2026, month, day, 18, 0, 0, DateTimeKind.Utc);
        var jwt = new JwtSecurityToken(notBefore: issued, expires: issued.AddHours(hours));
        AssertLegacyLifetime(jwt, issued.AddSeconds(1), TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"));
    }

    private static void AssertLegacyLifetime(JwtSecurityToken jwt, DateTime signedInBy, TimeZoneInfo zone)
    {
        // the legacy issuer reads the wall clock separately for each claim
        int seconds = (int)(signedInBy - jwt.ValidFrom).TotalSeconds;
        var expirations = Enumerable.Range(0, seconds + 1)
            .Select(offset => TimeZoneInfo.ConvertTimeFromUtc(jwt.ValidFrom.AddSeconds(offset), zone).AddDays(1))
            .Select(local => new DateTimeOffset(local, zone.GetUtcOffset(local)).UtcDateTime);
        Assert.Contains(jwt.ValidTo, expirations);
    }

    [Fact]
    public async Task DefaultSessionCompositionCompatibilityControl()
    {
        var user = await fixture.CreateUserAsync();
        using var client = await fixture.CreateAuthenticatedClientAsync(user);
        await SetAdmin(user.Id, true);
        await ExpectGet(client, Profile, HttpStatusCode.OK);
        await ExpectGet(client, Admin, HttpStatusCode.Forbidden);
    }

    private async Task SetAdmin(string id, bool enabled, bool rotateStamp = true)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync("Admin"))
            Assert.True((await roles.CreateAsync(new IdentityRole("Admin"))).Succeeded);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var user = await users.FindByIdAsync(id);
        Assert.NotNull(user);
        var result = enabled ? await users.AddToRoleAsync(user, "Admin") : await users.RemoveFromRoleAsync(user, "Admin");
        Assert.True(result.Succeeded);
        if (rotateStamp) Assert.True((await users.UpdateSecurityStampAsync(user)).Succeeded);
        await transaction.CommitAsync(Ct);
    }

    private static Dictionary<string, string?> Ring(string signer) => new()
    {
        ["SignIn:Enabled"] = "true",
        ["SessionValidation:ReadinessKey"] = "fixture-readiness",
        ["SessionValidation:ActiveKeyId"] = signer,
        ["SessionValidation:Keys:old:Version"] = "old-version",
        ["SessionValidation:Keys:new:Version"] = "new-version",
        ["SessionValidation:KeyMaterial:old-version"] = OldSecret,
        ["SessionValidation:KeyMaterial:new-version"] = NewSecret,
        ["AzureKeyVaultUrl"] = ""
    };

    private static HttpClient Open(WebApplicationFactory<Program> host) => host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    private static async Task<JwtSecurityToken> SignIn(HttpClient client, IdentityUser user, string password = ApiFixture.Password)
    {
        using var response = await ApiFixture.RequestTokenAsync(client, user.Email!, password);
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<ClientModels.AuthenticatedUser>(Ct);
        Assert.NotNull(token);
        Assert.Equal(user.Email, token.UserName);
        Authenticate(client, token.AccessToken);
        return new JwtSecurityTokenHandler().ReadJwtToken(token.AccessToken);
    }

    private static void Authenticate(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static async Task ExpectGet(HttpClient client, string path, HttpStatusCode status)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (path == "/ready") request.Headers.Add("X-Readiness-Key", "fixture-readiness");
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(status, response.StatusCode);
    }

    private static Task<HttpResponseMessage> WriteTask(HttpClient client, string userId, string name = "Fixture task")
    {
        var now = DateTimeOffset.UtcNow;
        return HttpClientJsonExtensions.PostAsJsonAsync(client, TaskWrite, new ClientModels.TaskModel
        {
            UserId = userId, TaskName = name, ClientLastUpdated = now, ServerLastUpdated = now, InboxIndex = 0
        }, Ct);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(TimeSpan elapsed)
        {
            _now += elapsed;
            _ticks += elapsed.Ticks;
        }
    }
}

// the API has no route that asks for a role, so the test hosts add one
[Authorize(Roles = "Admin")]
public sealed class AdminOnlyController : ControllerBase
{
    internal const string Address = "/test/admin";
    internal const string SecondAddress = "/test/admin/second";

    [HttpGet(Address)]
    [HttpGet(SecondAddress)]
    public IActionResult Get() => Ok();
}
