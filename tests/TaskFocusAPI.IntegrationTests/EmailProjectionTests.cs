using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;
using TaskFocusAPI.Services;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class EmailProjectionTests(ApiFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProfileAddressCatchesUpAfterDataStoreAndWorkerRestart()
    {
        var account = await fixture.CreateUserAsync();
        var before = await Profile(account.Id);
        var next = ApiFixture.NewEmail();
        using var disconnectedSql = new LoopbackSqlServer();
        await using var unreachable = disconnectedSql.CreateConnection();
        using var outage = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        outage.CancelAfter(TimeSpan.FromSeconds(15));
        var dropped = disconnectedSql.InterruptLoginAsync(reset: true, outage.Token, beforeLogin: true);
        await using (var interrupted = fixture.CreateFactory(dataConnection: unreachable.ConnectionString))
        {
            await using var scope = interrupted.Services.CreateAsyncScope();
            await Commit(scope.ServiceProvider, account.Id, next);
            await dropped;
            Assert.Equal(next, (await Pending(scope.ServiceProvider, account.Id))!.Email);
        }

        Assert.Equal(next, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
        Assert.Equal(account.Email, (await Profile(account.Id)).Email);
        await using var restarted = fixture.CreateFactory(projectionEnabled: true);
        await using var afterRestart = restarted.Services.CreateAsyncScope();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(25));
        while (await Pending(afterRestart.ServiceProvider, account.Id) is not null)
            await Task.Delay(TimeSpan.FromMilliseconds(250), window.Token);
        Assert.Equal(next, (await Profile(account.Id)).Email);
        AssertMetadata(before, await Profile(account.Id));
    }

    [Fact]
    public async Task DelayedDeliveryAndAcknowledgmentKeepTheLatestAddress()
    {
        var account = await fixture.CreateUserAsync(createProfile: false);
        await using var first = fixture.Factory.Services.CreateAsyncScope();
        await Commit(first.ServiceProvider, account.Id, ApiFixture.NewEmail());
        var older = Assert.IsType<PendingProfileEmail>(await Pending(first.ServiceProvider, account.Id));

        await using var second = fixture.Factory.Services.CreateAsyncScope();
        var next = ApiFixture.NewEmail();
        await Commit(second.ServiceProvider, account.Id, next);
        var latest = Assert.IsType<PendingProfileEmail>(await Pending(second.ServiceProvider, account.Id));
        Assert.True(latest.Revision > older.Revision);

        var worker = first.ServiceProvider.GetRequiredService<EmailProjection>();
        var auth = second.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var retryBefore = await auth.Database.SqlQuery<int>($"""
            SELECT RetrySeconds AS Value FROM dbo.ProfileEmailQueue WHERE UserId = {account.Id}
            """).SingleAsync(Ct);
        await worker.DeliverAsync(older, Ct);
        Assert.Equal(retryBefore, await auth.Database.SqlQuery<int>($"""
            SELECT RetrySeconds AS Value FROM dbo.ProfileEmailQueue WHERE UserId = {account.Id}
            """).SingleAsync(Ct));

        var data = second.ServiceProvider.GetRequiredService<IUserData>();
        await data.CreateUserAsync(new UserModel { Id = account.Id, FirstName = "Keep", LastName = "Name", Email = account.Email! });
        var before = await Profile(account.Id);
        Assert.True(await data.ProjectEmailAsync(account.Id, latest.Email, latest.Revision, Ct));
        await worker.DeliverAsync(older, Ct);
        Assert.Equal(latest, await Pending(second.ServiceProvider, account.Id));
        await worker.DeliverAsync(latest, Ct);
        Assert.Null(await Pending(second.ServiceProvider, account.Id));
        var after = await Profile(account.Id);
        Assert.Equal(next, after.Email);
        AssertMetadata(before, after);
    }

    [Fact]
    public async Task CommittedAddressIsRetriedWhenDataConnectionsAreBusy()
    {
        var account = await fixture.CreateUserAsync();
        var next = ApiFixture.NewEmail();
        var connectionString = SingleConnectionPool();
        await using var held = new SqlConnection(connectionString);
        await held.OpenAsync(Ct);
        await using var writer = fixture.CreateFactory(dataConnection: connectionString);
        await using var scope = writer.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();

        try
        {
            await Commit(services, account.Id, next);
            Assert.Equal(next, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
            Assert.Equal(account.Email, (await Profile(account.Id)).Email);
            Assert.Equal(next, (await Pending(services, account.Id))!.Email);
            Assert.Equal(10, await RetrySeconds(db, account.Id));

            await held.CloseAsync();
            await using var worker = fixture.CreateFactory(projectionEnabled: true, dataConnection: connectionString);
            _ = worker.Services;
            await WaitUntil(async () => await Pending(services, account.Id) is null);
            Assert.Equal(next, (await Profile(account.Id)).Email);
        }
        finally
        {
            await ClearPending(db, account.Id);
        }
    }

    [Fact]
    public async Task WorkerRetriesAfterDataConnectionsBecomeAvailable()
    {
        var account = await fixture.CreateUserAsync();
        var next = ApiFixture.NewEmail();
        var connectionString = SingleConnectionPool();
        await using var held = new SqlConnection(connectionString);
        await held.OpenAsync(Ct);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT dbo.ProfileEmailQueue(UserId, Email) VALUES ({account.Id}, {next})
            """, Ct);

        try
        {
            await using var host = fixture.CreateFactory(projectionEnabled: true, dataConnection: connectionString);
            var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            await WaitUntil(async () => stopping.IsCancellationRequested || await RetrySeconds(db, account.Id) >= 10);
            Assert.False(stopping.IsCancellationRequested, "The worker stopped the host while waiting for a Data connection.");
            Assert.Equal(account.Email, (await Profile(account.Id)).Email);

            await held.CloseAsync();
            await WaitUntil(async () => await Pending(services, account.Id) is null);
            Assert.False(stopping.IsCancellationRequested);
            Assert.Equal(next, (await Profile(account.Id)).Email);
        }
        finally
        {
            await ClearPending(db, account.Id);
        }
    }

    [Fact]
    public async Task WorkerRetriesAfterAuthConnectionsBecomeAvailable()
    {
        var account = await fixture.CreateUserAsync();
        var next = ApiFixture.NewEmail();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var auth = new SqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            ApplicationName = $"Profile email test {Guid.NewGuid():N}", MaxPoolSize = 1,
            ConnectTimeout = 5, ConnectRetryCount = 0
        };
        await using var held = new SqlConnection(auth.ConnectionString);
        await held.OpenAsync(Ct);
        await using var data = fixture.CreateDataConnection();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT dbo.ProfileEmailQueue(UserId, Email) VALUES ({account.Id}, {next})
            """, Ct);

        try
        {
            await using var host = new TaskFocusApiFactory(auth.ConnectionString, data.ConnectionString, projectionEnabled: true);
            var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            await Task.Delay(TimeSpan.FromSeconds(8), Ct);
            Assert.False(stopping.IsCancellationRequested);
            await held.CloseAsync();
            await WaitUntil(async () => await Pending(services, account.Id) is null);
            Assert.False(stopping.IsCancellationRequested);
            Assert.Equal(next, (await Profile(account.Id)).Email);
        }
        finally
        {
            await ClearPending(db, account.Id);
        }
    }

    [Fact]
    public async Task CommittedAddressIsReportedWhenAcknowledgmentMustRetry()
    {
        var account = await fixture.CreateUserAsync();
        var next = ApiFixture.NewEmail();
        await using var observer = fixture.Factory.Services.CreateAsyncScope();
        var db = observer.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var auth = new SqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            ApplicationName = $"Profile email acknowledgment {Guid.NewGuid():N}", MaxPoolSize = 1,
            ConnectTimeout = 5, ConnectRetryCount = 0
        };
        await using var data = fixture.CreateDataConnection();
        await using var held = new SqlConnection(auth.ConnectionString);
        await using var factory = new TaskFocusApiFactory(auth.ConnectionString, data.ConnectionString);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(held);
            services.AddTransient<IUserData, HoldAuthDuringDelivery>();
        }));
        await using var request = host.Services.CreateAsyncScope();
        try
        {
            var result = await Record.ExceptionAsync(() => Commit(request.ServiceProvider, account.Id, next));
            Assert.Equal(next, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
            Assert.Equal(next, (await Profile(account.Id)).Email);
            Assert.Equal(next, (await Pending(observer.ServiceProvider, account.Id))!.Email);

            await held.CloseAsync();
            await observer.ServiceProvider.GetRequiredService<EmailProjection>().TickAsync(Ct);
            Assert.Null(await Pending(observer.ServiceProvider, account.Id));
            Assert.Null(result);
        }
        finally
        {
            await ClearPending(db, account.Id);
        }
    }

    private sealed class HoldAuthDuringDelivery(ISqlDataAccess sql, SqlConnection held) : UserData(sql), IUserData
    {
        async Task<bool> IUserData.ProjectEmailAsync(string id, string email, long revision, CancellationToken ct)
        {
            await held.OpenAsync(ct);
            return await base.ProjectEmailAsync(id, email, revision, ct);
        }
    }

    [Fact]
    [Trait("Purpose", "TransactionControl")]
    public async Task AddressAndProjectionQueueCommitTogether()
    {
        var account = await fixture.CreateUserAsync();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER dbo.ProfileEmailQueueTest ON dbo.ProfileEmailQueue INSTEAD OF INSERT AS
            THROW 50100, 'Address queue temporarily unavailable.', 1;
            """, Ct);
        try
        {
            await Assert.ThrowsAsync<SqlException>(
                () => Commit(services, account.Id, ApiFixture.NewEmail()));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.ProfileEmailQueueTest", Ct);
        }
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
        Assert.Null(await Pending(services, account.Id));
    }

    private string SingleConnectionPool()
    {
        using var data = fixture.CreateDataConnection();
        return new SqlConnectionStringBuilder(data.ConnectionString)
        {
            ApplicationName = $"Profile email test {Guid.NewGuid():N}", MaxPoolSize = 1,
            ConnectTimeout = 5, ConnectRetryCount = 0
        }.ConnectionString;
    }

    private static Task<int> RetrySeconds(ApplicationDbContext db, string id) =>
        db.Database.SqlQuery<int>($"""
            SELECT RetrySeconds AS Value FROM dbo.ProfileEmailQueue WHERE UserId = {id}
            """).SingleAsync(Ct);

    private static Task ClearPending(ApplicationDbContext db, string id) =>
        db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.ProfileEmailQueue WHERE UserId = {id}", Ct);

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(25));
        while (!await condition())
            await Task.Delay(TimeSpan.FromMilliseconds(250), window.Token);
    }

    private static async Task Commit(IServiceProvider services, string id, string email)
    {
        var users = services.GetRequiredService<UserManager<IdentityUser>>();
        var projection = services.GetRequiredService<EmailProjection>();
        Assert.True(await projection.CommitAsync(id, async account =>
        {
            account.UserName = email;
            account.Email = email;
            return (await users.UpdateAsync(account)).Succeeded;
        }, Ct));
    }

    private static Task<PendingProfileEmail?> Pending(IServiceProvider services, string id) =>
        services.GetRequiredService<ApplicationDbContext>().Database.SqlQuery<PendingProfileEmail>($"""
            SELECT UserId, Email, Revision FROM dbo.ProfileEmailQueue WHERE UserId = {id}
            """).SingleOrDefaultAsync(Ct);

    private async Task<UserModel> Profile(string id)
    {
        await using var data = fixture.CreateDataConnection();
        return await data.QuerySingleAsync<UserModel>(new CommandDefinition("dbo.spUser_GetById", new { Id = id },
            commandType: System.Data.CommandType.StoredProcedure, cancellationToken: Ct));
    }

    private static void AssertMetadata(UserModel before, UserModel after)
    {
        Assert.Equal((before.FirstName, before.LastName, before.CreatedDate, before.ServerLastUpdated, before.ClientLastUpdated),
                     (after.FirstName, after.LastName, after.CreatedDate, after.ServerLastUpdated, after.ClientLastUpdated));
    }
}
