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
                data.StartTransaction("TaskFocusData");
                data.SaveDataInTransaction("dbo.spContext_Insert", context);
                var written = Assert.Single(data.LoadDataInTransaction<ContextModel, object>("dbo.spContext_GetAllForUser", userKey));
                Assert.Equal(context.ContextName, written.ContextName);

                if (commit)
                    data.CommitTransaction();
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
    }
}
