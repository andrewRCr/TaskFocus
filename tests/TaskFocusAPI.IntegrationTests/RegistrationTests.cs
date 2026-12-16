using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.Models;
using TaskFocusAPI.Models;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class RegistrationTests(ApiFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MigrationAloneProvidesOrdinaryRole()
    {
        // the separate catalog exercises the migrations without fixture setup
        await using var connection = fixture.CreateDataConnection();
        var cs = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal("TaskFocusData", cs.InitialCatalog);
        cs.InitialCatalog = "RegistrationMigrationAuth";
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Database.SetConnectionString(cs.ConnectionString);
        await db.Database.MigrateAsync(Ct);
        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Equal(1, await db.Roles.CountAsync(r => r.NormalizedName == "USER", Ct));
    }

    [Fact]
    public async Task NewProfileWaitsForConfirmation()
    {
        using var client = fixture.CreateClient();
        var (id, _) = await Register(client);
        Assert.Equal((0, 0), await DataRows(id));
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz")]
    public async Task RegistrationValidatesNamesBeforeCreatingAnAccount(string firstName)
    {
        using var client = fixture.CreateClient();
        var email = ApiFixture.NewEmail();
        using var response = await Post(client, "Register", new UserRegistrationModel(firstName, "Last", email, ApiFixture.Password));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await FindByEmail(email));
    }

    [Fact]
    public async Task RegistrationCompletesAfterInterruptedSettingsWrite()
    {
        using var client = fixture.CreateClient();
        var email = ApiFixture.NewEmail();
        var trigger = "dbo.RegistrationSettingsTest";
        await DataSql($"""
            CREATE TRIGGER {trigger} ON dbo.UserSettings AFTER INSERT AS
            THROW 50100, 'Settings temporarily unavailable.', 1;
            """);
        IdentityUser account;
        ConfirmEmailModel proof;
        try
        {
            // registration can send its confirmation while the profile write is unavailable
            var registration = await Register(client, email);
            proof = registration.Item2;
            account = (await fixture.FindIdentityUserAsync(registration.Item1))!;
            using var confirmation = await Post(client, "ConfirmEmail", proof);
            Assert.Equal(HttpStatusCode.InternalServerError, confirmation.StatusCode);
            Assert.Equal((0, 0), await DataRows(account.Id));
            Assert.False((await fixture.FindIdentityUserAsync(account.Id))!.EmailConfirmed);
        }
        finally
        {
            await DataSql($"DROP TRIGGER {trigger}");
        }

        using var retry = await Post(client, "ConfirmEmail", proof);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal((1, 1), await DataRows(account.Id));
    }

    [Fact]
    [Trait("Purpose", "Compatibility")]
    public async Task ConfirmationRetryPreservesExistingProfileAndPreferences()
    {
        using var client = fixture.CreateClient();
        var (id, proof) = await Register(client);

        await InterruptConfirmation(client, id, proof);
        Assert.Equal((1, 1), await DataRows(id));

        await DataSql("""
            UPDATE dbo.[User] SET FirstName = 'Edited' WHERE Id = @id;
            UPDATE dbo.UserSettings SET DeleteDelayDays = 19 WHERE Id = @id;
            """, id);
        using var retry = await Post(client, "ConfirmEmail", proof);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var app = await fixture.CreateAuthenticatedClientAsync(await fixture.FindIdentityUserAsync(id));
        Assert.Equal("Edited", (await app.GetFromJsonAsync<UserModel>("/api/User/GetCurrentUser", Ct))!.FirstName);
        Assert.Equal(19, (await app.GetFromJsonAsync<UserSettingsModel>("/api/User/GetCurrentUserSettings", Ct))!.DeleteDelayDays);
    }

    [Fact]
    [Trait("Purpose", "Compatibility")]
    public async Task RegistrationCompletesThroughResendAfterMailIsInterrupted()
    {
        using var client = fixture.CreateClient();
        var email = ApiFixture.NewEmail();
        fixture.Emails.FailNext = true;
        using var interrupted = await Post(client, "Register", new UserRegistrationModel("First", "Last", email, ApiFixture.Password));
        Assert.Equal(HttpStatusCode.InternalServerError, interrupted.StatusCode);
        var account = Assert.IsType<IdentityUser>(await FindByEmail(email));
        Assert.False(account.EmailConfirmed);
        using var duplicate = await Post(client, "Register", new UserRegistrationModel("Other", "Name", email, ApiFixture.Password));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(account.Id, (await FindByEmail(email))!.Id);
        using var password = await Post(client, "CheckPasswordValid", new CheckPasswordModel { Email = email, Password = ApiFixture.Password });
        Assert.True(await password.Content.ReadFromJsonAsync<bool>(Ct));
        using var resend = await Post(client, "SendEmailConfirmationLink", new UserModel { Email = email });
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
        using var confirmation = await Post(client, "ConfirmEmail", ReadProof(email));
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        using var app = await fixture.CreateAuthenticatedClientAsync(await fixture.FindIdentityUserAsync(account.Id));
        var profile = await app.GetFromJsonAsync<UserModel>("/api/User/GetCurrentUser", Ct);
        Assert.Equal(("First", "Last"), (profile!.FirstName, profile.LastName));
    }

    [Fact]
    public async Task PendingRegistrationKeepsOriginalNamesAfterInterruptedMailAndRepeatedSignUp()
    {
        using var client = fixture.CreateClient();
        var email = ApiFixture.NewEmail();
        fixture.Emails.FailNext = true;
        using var interrupted = await Post(client, "Register", new UserRegistrationModel("First", "Last", email, ApiFixture.Password));
        Assert.Equal(HttpStatusCode.InternalServerError, interrupted.StatusCode);
        var account = Assert.IsType<IdentityUser>(await FindByEmail(email));
        await AssertPendingNames(account.Id);

        using var duplicate = await Post(client, "Register", new UserRegistrationModel("Other", "Name", email, ApiFixture.Password));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(account.Id, (await FindByEmail(email))!.Id);
        await AssertPendingNames(account.Id);
    }

    [Fact]
    public async Task PendingRegistrationIsConsumedBySuccessfulConfirmation()
    {
        using var client = fixture.CreateClient();
        var (id, proof) = await Register(client);
        await AssertPendingNames(id);

        await InterruptConfirmation(client, id, proof);
        await AssertPendingNames(id);

        using var confirmation = await Post(client, "ConfirmEmail", proof);
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.True((await fixture.FindIdentityUserAsync(id))!.EmailConfirmed);
        Assert.Null(await PendingRegistration(id));

        await DataSql("""
            UPDATE dbo.[User] SET FirstName = 'Edited' WHERE Id = @id;
            UPDATE dbo.UserSettings SET DeleteDelayDays = 19 WHERE Id = @id;
            """, id);
        using var replay = await Post(client, "ConfirmEmail", proof);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Null(await PendingRegistration(id));
        using var app = await fixture.CreateAuthenticatedClientAsync(await fixture.FindIdentityUserAsync(id));
        var profile = (await app.GetFromJsonAsync<UserModel>("/api/User/GetCurrentUser", Ct))!;
        Assert.Equal(("Edited", "Last"), (profile.FirstName, profile.LastName));
        Assert.Equal(19, (await app.GetFromJsonAsync<UserSettingsModel>("/api/User/GetCurrentUserSettings", Ct))!.DeleteDelayDays);
    }

    [Fact]
    public async Task ConcurrentConfirmationsCompleteOneRegistration()
    {
        using var client = fixture.CreateClient();
        var (id, proof) = await Register(client);
        var bothRequests = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrived = 0;
        fixture.Tokens.BeforeValidation = account =>
        {
            if (account.Id != id) return Task.CompletedTask;
            if (Interlocked.Increment(ref arrived) >= 2) bothRequests.TrySetResult();
            return bothRequests.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        };
        try
        {
            HttpResponseMessage[] results = await Task.WhenAll(
                Post(client, "ConfirmEmail", proof), Post(client, "ConfirmEmail", proof));
            foreach (var result in results)
            {
                using (result) Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            }
        }
        finally
        {
            fixture.Tokens.BeforeValidation = null;
        }
        Assert.True((await fixture.FindIdentityUserAsync(id))!.EmailConfirmed);
        Assert.Equal((1, 1), await DataRows(id));
    }

    [Fact]
    [Trait("Purpose", "Compatibility")]
    public async Task RegistrationThroughMailSettingsAndContext()
    {
        using var client = fixture.CreateClient();
        var (id, proof) = await Register(client);
        using var confirmed = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/User/ConfirmEmail", proof, Ct);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var account = await fixture.FindIdentityUserAsync(id);
        Assert.NotNull(account);
        Assert.True(account.EmailConfirmed);
        using var app = await fixture.CreateAuthenticatedClientAsync(account);
        var settings = await app.GetFromJsonAsync<UserSettingsModel>("/api/User/GetCurrentUserSettings", Ct);
        Assert.NotNull(settings);
        Assert.Equal((7, 30), (settings.CleanUpDelayDays, settings.DeleteDelayDays));
        using var created = await HttpClientJsonExtensions.PostAsJsonAsync(app, "/api/Context/PostWithResult",
            new ContextModel { ContextName = "First context" }, Ct);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var row = await created.Content.ReadFromJsonAsync<ContextModel>(Ct);
        Assert.NotNull(row);
        Assert.Equal(id, row.UserId);
        Assert.True(row.Id > 0);
    }

    private async Task<(string, ConfirmEmailModel)> Register(HttpClient client, string? email = null)
    {
        email ??= ApiFixture.NewEmail().Replace("@", "+signup@");
        using var response = await Post(client, "Register", new UserRegistrationModel("First", "Last", email, ApiFixture.Password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var account = Assert.IsType<IdentityUser>(await FindByEmail(email));
        Assert.False(account.EmailConfirmed);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        Assert.Equal("User", Assert.Single(await users.GetRolesAsync(account)));
        return (account.Id, ReadProof(email));
    }

    private ConfirmEmailModel ReadProof(string email)
    {
        var message = Assert.Single(fixture.Emails.Messages, m => m.To.Mailboxes.Any(a => a.Address == email));
        var url = new Uri(WebUtility.HtmlDecode(Regex.Match(message.HtmlBody!, "href='([^']*)'").Groups[1].Value));
        Assert.Equal("/unconfirmedemail", url.AbsolutePath);
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal(email, query["email"].ToString());
        Assert.False(string.IsNullOrEmpty(query["token"].ToString()));
        return new ConfirmEmailModel { Email = email, Token = query["token"].ToString() };
    }

    private async Task<IdentityUser?> FindByEmail(string email)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByEmailAsync(email);
    }

    private async Task InterruptConfirmation(HttpClient client, string id, ConfirmEmailModel proof)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER dbo.RegistrationConfirmationTest ON dbo.AspNetUsers AFTER UPDATE AS
            IF UPDATE(EmailConfirmed)
                THROW 50100, 'Confirmation temporarily unavailable.', 1;
            """, Ct);
        try
        {
            using var interrupted = await Post(client, "ConfirmEmail", proof);
            Assert.Equal(HttpStatusCode.InternalServerError, interrupted.StatusCode);
            Assert.False((await fixture.FindIdentityUserAsync(id))!.EmailConfirmed);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.RegistrationConfirmationTest", Ct);
        }
    }

    private async Task AssertPendingNames(string id)
    {
        var pending = await PendingRegistration(id);
        Assert.NotNull(pending);
        Assert.NotNull(pending.Value);
        Assert.Equal(new[] { "First", "Last" }, JsonSerializer.Deserialize<string[]>(pending.Value));
    }

    private async Task<IdentityUserToken<string>?> PendingRegistration(string id)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.UserTokens.FindAsync([id, "TaskFocus.Registration", "Profile"], Ct);
    }

    private async Task<(int Profiles, int Settings)> DataRows(string id)
    {
        await using var connection = fixture.CreateDataConnection();
        return await connection.QuerySingleAsync<(int, int)>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM dbo.[User] WHERE Id = @id),
                   (SELECT COUNT(*) FROM dbo.UserSettings WHERE Id = @id)
            """, new { id }, cancellationToken: Ct));
    }

    private async Task DataSql(string sql, string? id = null)
    {
        await using var connection = fixture.CreateDataConnection();
        await connection.ExecuteAsync(new CommandDefinition(sql, new { id }, cancellationToken: Ct));
    }

    private static Task<HttpResponseMessage> Post<T>(HttpClient client, string action, T body) =>
        HttpClientJsonExtensions.PostAsJsonAsync(client, $"/api/User/{action}", body, Ct);
}
