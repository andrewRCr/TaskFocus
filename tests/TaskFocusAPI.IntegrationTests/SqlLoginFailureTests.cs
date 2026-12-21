using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;

namespace TaskFocusAPI.IntegrationTests
{
    [Collection(ApiCollection.Name)]
    public sealed class SqlLoginFailureTests(ApiFixture fixture)
    {
        [Theory]
        [InlineData("Password", "wrong-password", 18456)]
        [InlineData("Trust Server Certificate", false, -2146893019)]
        public async Task ServerLoginFailuresAreNotRetried(string keyword, object value, int number)
        {
            using var connection = fixture.CreateDataConnection();
            var settings = new SqlConnectionStringBuilder(connection.ConnectionString)
            {
                Encrypt = SqlConnectionEncryptOption.Mandatory,
                Pooling = false
            };
            settings[keyword] = value;
            connection.ConnectionString = settings.ConnectionString;
            var clock = new SqlRetryConfigurationTests.RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);

            var error = await Assert.ThrowsAsync<SqlException>(
                () => connection.OpenAsync(TestContext.Current.CancellationToken));

            Assert.Equal(number, error.Number);
            Assert.Empty(clock.Waits);
        }

        [Theory]
        [InlineData("direct", "SqlException")]
        [InlineData("wrapped", "InvalidOperationException")]
        public async Task AccountActionLogsSqlNumberWithoutExceptionDetails(string shape, string type)
        {
            await using var connection = fixture.CreateDataConnection();
            connection.ConnectionString = new SqlConnectionStringBuilder(connection.ConnectionString)
            {
                Password = "wrong-password",
                Pooling = false
            }.ConnectionString;
            var error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
            Exception failure = shape == "wrapped" ? new InvalidOperationException("Fixture account failure.", error) : error;
            var logs = new AccountTestLogs();
            await using var factory = fixture.CreateFactory(settings: new Dictionary<string, string?> { ["SignIn:Enabled"] = "false" });
            await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddScoped<IUserStore<IdentityUser>>(provider =>
                    new FailingUserStore(provider.GetRequiredService<ApplicationDbContext>(), failure));
                services.AddLogging(logging => logging.AddProvider(logs));
            }));
            using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

            const string address = "account-fixture@example.invalid";
            using var response = await ApiFixture.RequestTokenAsync(client, address, "password");

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var entry = Assert.Single(logs.Entries, entry => entry.Error?.Message.StartsWith("Account action ", StringComparison.Ordinal) == true);
            var logged = Assert.IsType<InvalidOperationException>(entry.Error);
            Assert.Contains($"({type}, SQL 18456)", logged.Message);
            Assert.DoesNotContain(address, logged.Message);
            Assert.DoesNotContain(error.Message, logged.Message);
            Assert.DoesNotContain("Fixture account failure.", logged.Message);
            Assert.Null(logged.InnerException);
        }

        private sealed class FailingUserStore(ApplicationDbContext db, Exception failure) : UserStore<IdentityUser>(db)
        {
            public override Task<IdentityUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default) =>
                Task.FromException<IdentityUser?>(failure);
        }
    }
}
