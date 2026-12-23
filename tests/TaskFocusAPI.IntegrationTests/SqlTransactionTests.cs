using System.Data;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.IntegrationTests
{
    [Collection(ApiCollection.Name)]
    public sealed class SqlTransactionTests(ApiFixture fixture)
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DisposingTransactionPersistsOnlyExplicitlyCommittedRows(bool commit)
        {
            var user = await fixture.CreateUserAsync();
            var now = DateTimeOffset.UtcNow;
            var context = new
            {
                UserId = user.Id,
                ContextName = "Transaction test",
                ClientLastUpdated = now,
                ServerLastUpdated = now
            };
            var userKey = new { Id = user.Id };

            using (var data = new SqlDataAccess(fixture.Configuration, NullLogger<SqlDataAccess>.Instance))
            {
                await data.StartTransactionAsync("TaskFocusData");
                await data.SaveDataInTransactionAsync("dbo.spContext_Insert", context);
                var written = Assert.Single(await data.LoadDataInTransactionAsync<ContextModel, object>("dbo.spContext_GetAllForUser", userKey));
                Assert.Equal(context.ContextName, written.ContextName);

                if (commit)
                    await data.CommitTransactionAsync();
            }

            await using var connection = fixture.CreateDataConnection();
            var rows = await connection.QueryAsync<ContextModel>(new CommandDefinition(
                "dbo.spContext_GetAllForUser", userKey, commandType: CommandType.StoredProcedure,
                cancellationToken: TestContext.Current.CancellationToken));

            if (commit)
                Assert.Equal(context.ContextName, Assert.Single(rows).ContextName);
            else
                Assert.Empty(rows);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ACallWaitingForSqlServerGivesItsThreadBack(bool save, bool inTransaction)
        {
            const string takeLock = "sys.sp_getapplock";
            const string database = "TaskFocusData";
            var ct = TestContext.Current.CancellationToken;
            var held = new { Resource = $"Waiting call {Guid.NewGuid():N}", LockMode = "Exclusive", LockOwner = "Session", LockTimeout = 15000 };
            await using var holder = fixture.CreateDataConnection();
            await holder.OpenAsync(ct);
            await holder.ExecuteAsync(new CommandDefinition(takeLock, held, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            using var data = new SqlDataAccess(fixture.Configuration, NullLogger<SqlDataAccess>.Instance);
            // with a pooled connection ready, only the call itself can give the thread back
            await data.SaveDataAsync("dbo.spContext_GetAllForUser", new { Id = "" }, database);
            if (inTransaction) await data.StartTransactionAsync(database);

            Task waiting = (save, inTransaction) switch
            {
                (false, false) => data.LoadDataAsync<int, object>(takeLock, held, database),
                (false, true) => data.LoadDataInTransactionAsync<int, object>(takeLock, held),
                (true, false) => data.SaveDataAsync(takeLock, held, database),
                (true, true) => data.SaveDataInTransactionAsync(takeLock, held)
            };
            // a synchronous call would come back only after its wait for the lock ran out
            var gaveThreadBack = !waiting.IsCompleted;
            await holder.ExecuteAsync(new CommandDefinition("sys.sp_releaseapplock", new { held.Resource, held.LockOwner },
                commandType: CommandType.StoredProcedure, cancellationToken: ct));
            await waiting;

            Assert.True(gaveThreadBack);
        }

        [Fact]
        public async Task ACommandThatOutlastsTheOpenLimitStillFinishes()
        {
            const string run = "sys.sp_executesql";
            const string database = "TaskFocusData";
            var retry = new SqlConnectionRetryProvider(TimeProvider.System, retryBudget: TimeSpan.Zero, maxConnectTimeout: 5);
            var slow = new { stmt = $"WAITFOR DELAY '{retry.OpenLimit + TimeSpan.FromSeconds(1)}'; SELECT 1;" };
            SqlDataAccess Create() => new(fixture.Configuration, NullLogger<SqlDataAccess>.Instance) { ConnectionRetry = retry };
            using var load = Create();
            using var save = Create();
            using var transaction = Create();
            await transaction.StartTransactionAsync(database);

            var loading = load.LoadDataAsync<int, object>(run, slow, database);
            await Task.WhenAll(loading, save.SaveDataAsync(run, slow, database), transaction.SaveDataInTransactionAsync(run, slow));
            await transaction.CommitTransactionAsync();

            Assert.Equal(1, Assert.Single(await loading));
        }
    }
}
