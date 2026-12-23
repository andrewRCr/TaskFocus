using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;

namespace TaskFocusAPI.IntegrationTests
{
    public sealed class SqlRetryConfigurationTests
    {
        [Theory]
        [InlineData(60, 15)]
        [InlineData(0, 15)]
        [InlineData(4, 4)]
        public async Task IdentityAndDapperShareBoundedConnectionRetries(int configuredTimeout, int expectedTimeout)
        {
            string connectionString = $"Server=localhost;Connect Timeout={configuredTimeout};ConnectRetryCount=5;ConnectRetryInterval=2";
            await using var factory = new TaskFocusApiFactory(connectionString, connectionString);
            await using var scope = factory.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var dataAccess = Assert.IsType<SqlDataAccess>(scope.ServiceProvider.GetRequiredService<ISqlDataAccess>());
            var identity = Assert.IsType<SqlConnection>(context.Database.GetDbConnection());
            using var data = dataAccess.CreateConnection("TaskFocusData");

            Assert.IsType<SqlConnectionRetryProvider>(identity.RetryLogicProvider);
            Assert.Same(identity.RetryLogicProvider, data.RetryLogicProvider);
            Assert.False(context.Database.CreateExecutionStrategy().RetriesOnFailure);

            foreach (var connection in new[] { identity, data })
            {
                Assert.Equal(expectedTimeout, connection.ConnectionTimeout);
                var settings = new SqlConnectionStringBuilder(connection.ConnectionString);
                Assert.Equal(5, settings.ConnectRetryCount);
                Assert.Equal(2, settings.ConnectRetryInterval);
                using var command = connection.CreateCommand();
                Assert.Equal(1, command.RetryLogicProvider.RetryLogic.NumberOfTries);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SqlClientReportsAnInterruptedLoginAsFatalTransportError(bool reset)
        {
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            using var timeout = LoginTestTimeout();
            var exchange = server.InterruptLoginAsync(reset, timeout.Token);

            var error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(timeout.Token));
            await exchange;

            Assert.Equal(0, error.Number);
            Assert.Equal(20, error.Class);
            Assert.Single(error.Errors);
            if (reset)
            {
                var io = Assert.IsType<IOException>(error.InnerException);
                Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(io.InnerException).SocketErrorCode);
            }
            else
            {
                Assert.Null(error.InnerException);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task InterruptedLoginIsRetriedAndTheNextOpenSucceeds(bool reset, bool beforeLogin)
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);

            var interrupted = server.InterruptLoginAsync(reset, timeout.Token, beforeLogin);
            var open = connection.OpenAsync(timeout.Token);
            await interrupted;

            // surface a first-attempt failure while the server is waiting for a second connection
            var accepted = server.AcceptLoginAsync(timeout.Token);
            if (await Task.WhenAny(open, accepted) == open)
            {
                await open;
            }
            await accepted;
            await open;

            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Single(clock.Waits);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SynchronousAndAsynchronousOpensMakeTheSameTries(bool synchronous)
        {
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);
            var tries = CountUntilCancelledAsync(() => server.InterruptLoginAsync(true, timeout.Token));

            var error = await Assert.ThrowsAsync<SqlException>(
                () => synchronous ? Task.Run(connection.Open, timeout.Token) : connection.OpenAsync(timeout.Token));
            await timeout.CancelAsync();

            Assert.Equal(0, error.Number);
            Assert.Equal(4, await tries);
            Assert.Collection(clock.Waits,
                first => Assert.InRange(first.TotalSeconds, 2.4, 3.6),
                second => Assert.InRange(second.TotalSeconds, 7.2, 10.8),
                third => Assert.InRange(third.TotalSeconds, 11.2, 14));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DataCallRetriesItsOpenButNeverItsCommand(bool save)
        {
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            using var timeout = LoginTestTimeout();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:TaskFocusData"] = connection.ConnectionString
            }).Build();
            using var data = new SqlDataAccess(configuration, NullLogger<SqlDataAccess>.Instance);
            var interrupted = server.InterruptLoginAsync(true, timeout.Token);

            Task call = save
                ? data.SaveDataAsync("dbo.spTask_Insert", new { Id = 1 }, "TaskFocusData")
                : data.LoadDataAsync<int, object>("dbo.spTask_InsertForUser", new { Id = 1 }, "TaskFocusData");
            await interrupted;
            var commands = CountUntilCancelledAsync(() => server.DropProcedureCallAsync(timeout.Token));
            await Assert.ThrowsAsync<SqlException>(() => call);
            await timeout.CancelAsync();

            Assert.Equal(1, await commands);
        }

        [Fact]
        public async Task OpensQueuedBehindAStalledLoginEndWithinTheLimit()
        {
            // nothing answers on this server, so every login stalls
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            var settings = new SqlConnectionStringBuilder(connection.ConnectionString)
            {
                Pooling = true,
                // SqlClient's default for Azure SQL. with blocking on, the first failure would empty the queue.
                PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:TaskFocusData"] = settings.ConnectionString
            }).Build();
            var retry = new SqlConnectionRetryProvider(TimeProvider.System, retryBudget: TimeSpan.FromSeconds(1), maxConnectTimeout: 1);
            var clock = Stopwatch.StartNew();

            var errors = await Task.WhenAll(Enumerable.Range(0, 20).Select(async index =>
            {
                using var data = new SqlDataAccess(configuration, NullLogger<SqlDataAccess>.Instance) { ConnectionRetry = retry };
                return await Record.ExceptionAsync(() => index % 2 == 0
                    ? data.StartTransactionAsync("TaskFocusData")
                    : data.SaveDataAsync("dbo.spTask_Insert", new { Id = 1 }, "TaskFocusData"));
            }));

            // the limit is two seconds. without it, the logins time out one after another for twenty.
            Assert.InRange(clock.Elapsed.TotalSeconds, 0, 10);
            Assert.All(errors, error => Assert.True(error is TimeoutException or SqlException { Number: -2 }, $"{error}"));
            Assert.Contains(errors, error => error is TimeoutException);
        }

        [Fact]
        public void SharedProviderLimitsAnOpenToItsBudgetAndOneConnectTimeout()
        {
            Assert.Equal(TimeSpan.FromSeconds(45), SqlConnectionRetryProvider.Instance.OpenLimit);
        }

        private static async Task<int> CountUntilCancelledAsync(Func<Task> exchange)
        {
            for (var count = 0; ; count++)
            {
                try { await exchange(); }
                catch (OperationCanceledException) { return count; }
            }
        }

        [Fact]
        public async Task LoginResetCannotStartAnotherAttemptAfterTheDeadline()
        {
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock { TimerOverrun = ThirtySeconds };
            new SqlConnectionRetryProvider(clock).Configure(connection);
            var exchange = server.InterruptLoginAsync(true, timeout.Token);

            var error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(timeout.Token));
            await exchange;

            Assert.Equal(0, error.Number);
            Assert.Single(clock.Waits);
        }

        [Fact]
        public async Task UnsupportedEncryptionIsNotRetried()
        {
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection(requireEncryption: true);
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);
            var exchange = server.RejectPreLoginAsync(timeout.Token);

            var error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(timeout.Token));
            await exchange;

            Assert.Equal(20, error.Number);
            Assert.Equal(20, error.Class);
            Assert.Empty(clock.Waits);
        }

        [Fact]
        public async Task TcpConnectionRefusalIsNotRetried()
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            using var connection = LoopbackSqlServer.CreateConnection((IPEndPoint)socket.LocalEndPoint!);
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);

            await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(timeout.Token));

            Assert.Empty(clock.Waits);
        }

        [Fact]
        public async Task UnresolvableHostIsNotRetried()
        {
            using var connection = new SqlConnection("Server=tcp:taskfocus.invalid,1433;Connect Timeout=5");
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);

            var error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(timeout.Token));

            Assert.Equal(11001, error.Number);
            Assert.Empty(clock.Waits);
        }

        [Fact]
        public async Task SqlFirewallRefusalIsNotRetried()
        {
            using var server = new LoopbackSqlServer();
            using var connection = server.CreateConnection();
            using var timeout = LoginTestTimeout();
            var clock = new RetryClock();
            new SqlConnectionRetryProvider(clock).Configure(connection);
            var exchange = server.RefuseLoginByFirewallAsync(timeout.Token);

            var error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(timeout.Token));
            await exchange;

            Assert.Equal(40615, error.Number);
            Assert.Empty(clock.Waits);
        }

        [Fact]
        public async Task SlowConnectionAttemptsCountAgainstTheRetryBudget()
        {
            var clock = new RetryClock();
            var failure = new TimeoutException();
            var provider = new SqlConnectionRetryProvider(clock, ex => ex == failure, ThirtySeconds);
            var attempts = new List<TimeSpan>();

            var actual = await Assert.ThrowsAsync<TimeoutException>(() => provider.ExecuteAsync(this, () =>
            {
                attempts.Add(clock.Elapsed);
                // the first and last opens use up their connection timeout. the middle one fails immediately.
                if (attempts.Count != 2)
                {
                    clock.Advance(TimeSpan.FromSeconds(15));
                }
                return Task.FromException(failure);
            }, TestContext.Current.CancellationToken));

            Assert.Same(failure, actual);
            Assert.Collection(clock.Waits,
                first => Assert.InRange(first.TotalSeconds, 2.4, 3.6),
                second => Assert.InRange(second.TotalSeconds, 7.2, 10.8));
            var secondAttempt = TimeSpan.FromSeconds(15) + clock.Waits[0];
            var thirdAttempt = secondAttempt + clock.Waits[1];
            Assert.Equal(new[] { TimeSpan.Zero, secondAttempt, thirdAttempt }, attempts);
            Assert.Equal(thirdAttempt + TimeSpan.FromSeconds(15), clock.Elapsed);
        }

        [Theory]
        [InlineData(true, 28, 0, 0)]
        [InlineData(true, 25, 5, 1)]
        [InlineData(false, 28, 0, 0)]
        [InlineData(false, 25, 5, 1)]
        public async Task RetryCannotStartAtOrAfterTheDeadline(bool synchronous, int firstAttemptSeconds, int timerOverrunSeconds, int expectedWaits)
        {
            var clock = new RetryClock { TimerOverrun = TimeSpan.FromSeconds(timerOverrunSeconds) };
            var failure = new TimeoutException();
            var provider = new SqlConnectionRetryProvider(clock, ex => ex == failure, ThirtySeconds);
            int attempts = 0;

            int Attempt()
            {
                attempts++;
                clock.Advance(TimeSpan.FromSeconds(firstAttemptSeconds));
                throw failure;
            }

            var actual = synchronous
                ? Assert.Throws<TimeoutException>(() => provider.Execute(this, Attempt))
                : await Assert.ThrowsAsync<TimeoutException>(() => provider.ExecuteAsync(this, async () =>
                {
                    await Task.Yield();
                    return Attempt();
                }, TestContext.Current.CancellationToken));

            Assert.Same(failure, actual);
            Assert.Equal(1, attempts);
            Assert.Equal(expectedWaits, clock.Waits.Count);
        }

        private static readonly TimeSpan ThirtySeconds = TimeSpan.FromSeconds(30);

        private static CancellationTokenSource LoginTestTimeout()
        {
            var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            return timeout;
        }

        [Fact]
        public void SharedProviderUsesTheThirtySecondBudget()
        {
            Assert.Equal(ThirtySeconds, SqlConnectionRetryProvider.DefaultRetryBudget);
            Assert.Equal(ThirtySeconds, SqlConnectionRetryProvider.Instance.RetryBudget);
        }

        internal sealed class RetryClock : TimeProvider
        {
            public TimeSpan Elapsed { get; private set; }
            public TimeSpan TimerOverrun { get; init; }
            public List<TimeSpan> Waits { get; } = new();
            public override long TimestampFrequency => TimeSpan.TicksPerSecond;
            public override long GetTimestamp() => Elapsed.Ticks;

            public void Advance(TimeSpan time) => Elapsed += time;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                Waits.Add(dueTime);
                Advance(dueTime + TimerOverrun);
                callback(state);
                return new CompletedTimer();
            }

            private sealed class CompletedTimer : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period) => false;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }
}
