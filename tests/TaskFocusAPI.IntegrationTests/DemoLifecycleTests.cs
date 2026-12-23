using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.IntegrationTests;

public sealed partial class DemoTests
{
    private const string Busy = "The demo is busy. Try again later.";
    private const string ProfileInsertFailure = """
        CREATE TRIGGER dbo.DemoProfileInsertTest ON dbo.UserSettings AFTER INSERT AS
        THROW 50100, 'Settings temporarily unavailable.', 1;
        """;
    private const string RoleInsertFailure = """
        CREATE TRIGGER dbo.DemoRoleInsertTest ON dbo.AspNetUserRoles AFTER INSERT AS
        THROW 50100, 'Role assignment temporarily unavailable.', 1;
        """;
    private const string AccountDeleteFailure = """
        CREATE TRIGGER dbo.DemoAccountDeleteTest ON dbo.AspNetUsers AFTER DELETE AS
        THROW 50100, 'Account removal temporarily unavailable.', 1;
        """;

    [Fact]
    public async Task EachVisitorAddressHasItsOwnQuotaBeforeTheSharedQuota()
    {
        await using var host = fixture.CreateFactory(settings: Settings());
        using var client = Open(host);
        await Expect(Post(client, Today, "198.51.100.1"), HttpStatusCode.OK);
        for (var i = 0; i < 3; i++)
            await Expect(Post(client, Today, $"198.51.100.{10 + i}, 203.0.113.2:{19000 + i}"), HttpStatusCode.OK);
        await ExpectBusy(Post(client, Today, "198.51.100.20, 203.0.113.2"));
        for (var i = 0; i < 16; i++)
            await Expect(Post(client, Today, $"203.0.113.{3 + i}"), HttpStatusCode.OK);
        await ExpectBusy(Post(client, Today, "203.0.113.19"));
    }

    [Fact]
    public async Task AnAddressTheVisitorSendsIsNotCountedWithoutAProxy()
    {
        var settings = Settings();
        settings.Remove("ForwardedHeaders_Enabled");
        await using var host = fixture.CreateFactory(settings: settings);
        using var client = Open(host);
        for (var i = 0; i < 3; i++)
            await Expect(Post(client, Today, $"198.51.100.{10 + i}"), HttpStatusCode.OK);
        await ExpectBusy(Post(client, Today, "198.51.100.20"));
    }

    [Fact]
    public async Task ANewWorkspaceIsRefusedWhenOneHundredExist()
    {
        await using var host = fixture.CreateFactory(settings: Settings());
        using var client = Open(host);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var existing = await db.Users.CountAsync(user => user.Id.StartsWith("demo-") && user.Id.Length == 52, Ct);
        var temporary = Enumerable.Range(0, 99 - existing)
            .Select(_ => new IdentityUser { Id = DemoId(DateTimeOffset.UtcNow) }).ToArray();
        db.Users.AddRange(temporary);
        await db.SaveChangesAsync(Ct);
        try
        {
            await Expect(Post(client, Today), HttpStatusCode.OK);
            await ExpectBusy(Post(client, Today));
        }
        finally
        {
            db.Users.RemoveRange(temporary);
            await db.SaveChangesAsync(Ct);
        }
    }

    [Theory]
    [InlineData("refused login", 18456)]
    [InlineData("locked table", 1222)]
    [InlineData("unsaved role", 50100)]
    public async Task AFailingAccountStoreIsReportedAsUnavailable(string failure, int number)
    {
        await using var factory = fixture.CreateFactory(settings: Settings());
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<AccountTestLogs>();
            services.AddSingleton<ILoggerProvider>(provider => provider.GetRequiredService<AccountTestLogs>());
            services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(new StoreFault(failure)));
        }));
        using var client = Open(host);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var logs = host.Services.GetRequiredService<AccountTestLogs>().Entries;
        var accounts = await db.Users.CountAsync(Ct);
        if (failure == "unsaved role") await db.Database.ExecuteSqlRawAsync(RoleInsertFailure, Ct);
        try
        {
            await using var held = await db.Database.BeginTransactionAsync(Ct);
            if (failure == "locked table")
                await db.Database.ExecuteSqlRawAsync("SELECT TOP 1 Id FROM dbo.AspNetUsers WITH (TABLOCKX, HOLDLOCK)", Ct);

            await Expect(Post(client, Today), HttpStatusCode.ServiceUnavailable);
            if (failure != "unsaved role")
            {
                await Expect(ApiFixture.RequestTokenAsync(client, ApiFixture.NewEmail(), ApiFixture.Password), HttpStatusCode.ServiceUnavailable);
                Assert.Contains(logs, entry => entry.Error is null && entry.Message.StartsWith("Could not read or update the account session ")
                    && entry.Message.EndsWith($"(SqlException, SQL {number})."));
            }
        }
        finally
        {
            if (failure == "unsaved role") await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.DemoRoleInsertTest", Ct);
        }

        Assert.Equal(accounts, await db.Users.CountAsync(Ct));
        Assert.Contains(logs, entry => entry.Error is null && entry.Message == $"Could not create a demo account (SqlException, SQL {number}).");
    }

    private sealed class StoreFault(string failure) : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (failure == "refused login")
                connection.ConnectionString = new SqlConnectionStringBuilder(connection.ConnectionString)
                {
                    Password = "wrong-password", Pooling = false
                }.ConnectionString;
            return ValueTask.FromResult(result);
        }

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (failure == "locked table") await connection.ExecuteAsync("SET LOCK_TIMEOUT 0");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedWorkspaceCreationRollsBackAndTheAccountIsRemoved(bool delayAccountRemoval)
    {
        var clock = new DemoClock();
        await using var host = fixture.CreateFactory(settings: Settings());
        await using var timedHost = WithClock(host, clock);
        using var client = Open(timedHost);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var data = fixture.CreateDataConnection();
        var before = await Counts(data);
        var accounts = await db.Users.Select(user => user.Id).ToListAsync(Ct);
        var dataFailure = delayAccountRemoval ? """
            ALTER TABLE dbo.Task WITH NOCHECK ADD CONSTRAINT DemoTaskInsertTest CHECK (TaskName <> N'Bag fallen leaves');
            """ : ProfileInsertFailure;
        await data.ExecuteAsync(new CommandDefinition(dataFailure, cancellationToken: Ct));
        if (delayAccountRemoval) await db.Database.ExecuteSqlRawAsync(AccountDeleteFailure, Ct);
        string? remaining = null;
        try
        {
            await Expect(Post(client, Today), HttpStatusCode.ServiceUnavailable);
            Assert.Equal(before, await Counts(data));
            var after = (await db.Users.Select(user => user.Id).ToListAsync(Ct)).Except(accounts);
            if (delayAccountRemoval) remaining = Assert.Single(after);
            else Assert.Empty(after);
        }
        finally
        {
            var removeDataFailure = delayAccountRemoval ? "ALTER TABLE dbo.Task DROP CONSTRAINT DemoTaskInsertTest"
                : "DROP TRIGGER dbo.DemoProfileInsertTest";
            await data.ExecuteAsync(new CommandDefinition(removeDataFailure, cancellationToken: Ct));
            if (delayAccountRemoval) await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.DemoAccountDeleteTest", Ct);
        }
        if (remaining is not null)
        {
            clock.Now = DateTimeOffset.UtcNow.AddHours(26);
            await clock.Tick();
            await WaitUntil(async () => await fixture.FindIdentityUserAsync(remaining) is null);
        }
    }

    [Fact]
    public async Task AWorkspaceSavedWithoutAnAnswerIsRemovedWithItsAccount()
    {
        await using var factory = fixture.CreateFactory(settings: Settings());
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddTransient<SqlDataAccess>();
            services.AddTransient<ISqlDataAccess>(provider => LostCommitAnswer.Around(provider.GetRequiredService<SqlDataAccess>()));
        }));
        using var client = Open(host);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var data = fixture.CreateDataConnection();
        var before = (await db.Users.CountAsync(Ct), await Counts(data));
        await Expect(Post(client, Today), HttpStatusCode.ServiceUnavailable);
        Assert.Equal(before, (await db.Users.CountAsync(Ct), await Counts(data)));
    }

    [Theory]
    [InlineData("account confirmation")]
    [InlineData("workspace")]
    [InlineData("account removal")]
    public async Task CleanupRetriesEachStepInOrder(string interruptedStep)
    {
        var clock = new DemoClock();
        await using var factory = fixture.CreateFactory(settings: Settings());
        await using var host = WithClock(factory, clock);
        using var client = Open(host);
        var credentials = await Start(client);
        await SignIn(client, credentials);
        var demo = (await client.GetFromJsonAsync<UserModel>(Profile, Ct))!;
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.UserTokens.Add(new IdentityUserToken<string> { UserId = demo.Id, LoginProvider = "Fixture", Name = "Pending" });
        await db.SaveChangesAsync(Ct);
        await using var data = fixture.CreateDataConnection();
        var dataFailure = interruptedStep == "workspace";
        var firstFailure = interruptedStep == "account confirmation";
        var trigger = firstFailure ? """
            CREATE TRIGGER dbo.DemoAccountDeleteTest ON dbo.AspNetUsers AFTER UPDATE AS
            THROW 50100, 'Account updates temporarily unavailable.', 1;
            """ : AccountDeleteFailure;
        if (dataFailure)
            await data.ExecuteAsync(new CommandDefinition("""
                CREATE TRIGGER dbo.DemoProfileDeleteTest ON dbo.[User] AFTER DELETE AS
                THROW 50100, 'Profile removal temporarily unavailable.', 1;
                """, cancellationToken: Ct));
        else
            await db.Database.ExecuteSqlRawAsync(trigger, Ct);

        try
        {
            clock.Now = DateTimeOffset.UtcNow.AddHours(26);
            await clock.Tick();
            var logs = host.Services.GetRequiredService<AccountTestLogs>();
            await WaitUntil(() => Task.FromResult(logs.Entries.Any(entry => entry.Message.Contains(demo.Id))));
            var stored = (await fixture.FindIdentityUserAsync(demo.Id))!;
            Assert.Equal(firstFailure, stored.EmailConfirmed);
            var counts = await Counts(data, demo.Id);
            var profileStays = interruptedStep != "account removal";
            Assert.Equal(profileStays ? (1, 1, 7, 7, 30) : (0, 0, 0, 0, 0), counts);
            await Expect(client.GetAsync(Tasks, Ct), firstFailure ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            if (!firstFailure)
                await Expect(ApiFixture.RequestTokenAsync(client, credentials.Email, credentials.Password), HttpStatusCode.BadRequest);
        }
        finally
        {
            if (dataFailure)
                await data.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.DemoProfileDeleteTest", cancellationToken: Ct));
            else
                await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.DemoAccountDeleteTest", Ct);
        }

        await clock.Tick();
        await WaitUntil(async () => await fixture.FindIdentityUserAsync(demo.Id) is null);
        Assert.Equal((0, 0, 0, 0, 0), await Counts(data, demo.Id));
        Assert.False(await db.UserRoles.AnyAsync(role => role.UserId == demo.Id, Ct));
        Assert.False(await db.UserTokens.AnyAsync(token => token.UserId == demo.Id, Ct));
    }

    [Fact]
    public async Task CleanupRunsWithBothSwitchesOffAndKeepsOtherAccounts()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var clock = new DemoClock { Now = now };
        var settings = Settings(signIn: false);
        settings.Remove("Demo:Enabled");
        await using var factory = fixture.CreateFactory(settings: settings);
        await using var host = WithClock(factory, clock);
        using var client = Open(host);
        var old = await CreateFixtureDemo(start: now.AddHours(-25).AddMinutes(-1));
        var recent = await CreateFixtureDemo(start: now.AddHours(-25));
        var lookalike = await fixture.CreateUserAsync(email: $"demo-{Guid.NewGuid():N}@demo.invalid");
        var other = await fixture.CreateUserAsync(id: DemoId(now.AddHours(-26)) + "-other");
        await SignIn(client, new Credentials(old.Email!, ApiFixture.Password));
        await Expect(WriteTask(client), HttpStatusCode.OK);
        await clock.Tick();
        await WaitUntil(async () => await fixture.FindIdentityUserAsync(old.Id) is null);
        Assert.Equal([TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)], clock.Waits);
        Assert.Empty((await client.GetFromJsonAsync<List<TaskModel>>(Tasks, Ct))!);
        using var refused = await WriteTask(client);
        Assert.False(refused.IsSuccessStatusCode);
        await using var data = fixture.CreateDataConnection();
        Assert.Equal((0, 0, 0, 0, 0), await Counts(data, old.Id));
        foreach (var kept in new[] { recent, lookalike, other })
        {
            Assert.NotNull(await fixture.FindIdentityUserAsync(kept.Id));
            Assert.Equal((1, 1, 0, 0, 0), await Counts(data, kept.Id));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DemoEmailChangeSendsNothing(bool signIn)
    {
        await using var host = fixture.CreateFactory(settings: Settings(signIn));
        using var client = Open(host);
        var account = await CreateFixtureDemo();
        await SignIn(client, new Credentials(account.Email!, ApiFixture.Password));
        await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change, new { account.Id, Email = ApiFixture.NewEmail() }, Ct),
            signIn ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        Assert.Empty(host.Emails.Messages);
    }

    internal class LostCommitAnswer : DispatchProxy
    {
        private ISqlDataAccess _data = null!;

        internal static ISqlDataAccess Around(ISqlDataAccess data)
        {
            var proxy = Create<ISqlDataAccess, LostCommitAnswer>();
            ((LostCommitAnswer)proxy)._data = data;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var result = method!.Invoke(_data, BindingFlags.DoNotWrapExceptions, null, arguments, null);
            return method.Name == nameof(ISqlDataAccess.CommitTransactionAsync) ? LoseAnswerAsync((Task)result!) : result;
        }

        private static async Task LoseAnswerAsync(Task commit)
        {
            await commit;
            throw new IOException("Connection lost.");
        }
    }

    private async Task<IdentityUser> CreateFixtureDemo(DateTimeOffset? start = null) =>
        await fixture.CreateUserAsync(email: $"demo-{Guid.NewGuid():N}@demo.invalid", id: DemoId(start ?? DateTimeOffset.UtcNow));

    private static async Task ExpectBusy(Task<HttpResponseMessage> operation)
    {
        using var response = await operation;
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains(Busy, await response.Content.ReadAsStringAsync(Ct));
    }

    private static Task<HttpResponseMessage> WriteTask(HttpClient client) =>
        HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/task/post", new TaskModel
        {
            TaskName = "Fixture task", InboxIndex = 0, ClientLastUpdated = DateTimeOffset.UtcNow, ServerLastUpdated = DateTimeOffset.UtcNow
        }, Ct);

    private static Task<(int, int, int, int, int)> Counts(SqlConnection data, string? id = null) =>
        data.QuerySingleAsync<(int, int, int, int, int)>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM dbo.[User] WHERE @id IS NULL OR Id = @id),
                   (SELECT COUNT(*) FROM dbo.UserSettings WHERE @id IS NULL OR Id = @id),
                   (SELECT COUNT(*) FROM dbo.Context WHERE @id IS NULL OR UserId = @id),
                   (SELECT COUNT(*) FROM dbo.Project WHERE @id IS NULL OR UserId = @id),
                   (SELECT COUNT(*) FROM dbo.Task WHERE @id IS NULL OR UserId = @id);
            """, new { id }, cancellationToken: Ct));

    private static async Task WaitUntil(Func<Task<bool>> predicate)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await predicate()) await Task.Delay(50, window.Token);
    }
}
