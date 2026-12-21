using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using Azure.Core;
using Azure.Core.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaskFocusAPI.Services;

namespace TaskFocusAPI.IntegrationTests;

[CollectionDefinition(nameof(SigningKeyAvailabilityTests), DisableParallelization = true)]
public sealed class SigningKeyAvailabilityCollection;

[Collection(nameof(SigningKeyAvailabilityTests))]
public sealed class SigningKeyAvailabilityTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("transport", false)]
    [InlineData("timeout", false)]
    [InlineData("transport", true)]
    [InlineData("timeout", true)]
    public async Task SigningKeyLoadFailureRecoversOnBackgroundRetry(string failure, bool firstLoadReturns503)
    {
        using var vault = new OfflineVault(firstLoadReturns503 ? "unavailable" : failure);
        var clock = new SigningKeyTestClock();
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock);
        using var client = Open(host);

        Assert.Equal(4, vault.Attempts);
        await Expect(client, "/health", HttpStatusCode.OK);
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(4, vault.Attempts);

        vault.Mode = failure;
        await clock.FireRetry();
        var nextRetry = await clock.TakeTimer(TimeSpan.FromSeconds(5));
        Assert.Equal(8, vault.Attempts);
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(8, vault.Attempts);

        vault.Mode = "healthy";
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(8, vault.Attempts);
        nextRetry.Fire();
        await KeyWorker(host).WaitAsync(Wait, Ct);
        await Expect(client, "/ready", HttpStatusCode.OK);
        await Expect(client, "/ready", HttpStatusCode.OK);
        Assert.Equal(9, vault.Attempts);
    }

    [Fact]
    public async Task SlowSigningKeyStoreHasABoundedStartupWait()
    {
        using var vault = new OfflineVault("slow", networkTimeout: TimeSpan.FromSeconds(20), retries: 0);
        await using var host = CreateFactory();
        var timer = Stopwatch.StartNew();
        using var client = Open(host);
        await Expect(client, "/health", HttpStatusCode.OK);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(9), $"Startup took {timer.Elapsed}.");
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(1, vault.Attempts);
    }

    [Fact]
    public async Task SuccessfullyReadKeyCountsWhenTheDeadlineExpiresDuringValidation()
    {
        using var vault = new OfflineVault("healthy", retries: 0);
        var clock = new SigningKeyTestClock { ExpireOnUtcRead = true };
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock);
        using var client = Open(host);

        await Expect(client, "/ready", HttpStatusCode.OK);
        Assert.True(clock.DeadlineExpired);
        Assert.Equal(1, vault.Attempts);
    }

    [Fact]
    public async Task SigningKeysRecoverAfterTwoFailuresWithoutARequest()
    {
        using var vault = new OfflineVault("healthy", retries: 0, failuresBeforeMode: 2);
        var clock = new SigningKeyTestClock();
        using var logs = new AccountTestLogs();
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock, logs);
        using var client = Open(host);

        Assert.Equal(1, vault.Attempts);
        await clock.FireRetry();
        await clock.FireRetry();
        await KeyWorker(host).WaitAsync(Wait, Ct);

        Assert.Equal(3, vault.Attempts);
        await Expect(client, "/ready", HttpStatusCode.OK);
        Assert.Equal(3, vault.Attempts);
        Assert.False(clock.HasPendingTimers);
        Assert.Equal(2, logs.Entries.Count(entry => entry.Message == "Could not prepare the JWT signing key set."));
        var recovery = Assert.Single(logs.Entries, entry => entry.Message == "The JWT signing key set is now available.");
        Assert.Equal(LogLevel.Warning, recovery.Level);
    }

    [Fact]
    public async Task RequestsReturnUnavailableWhileAVaultReadHangs()
    {
        using var vault = new OfflineVault("hang", TimeSpan.FromSeconds(30), retries: 0, failuresBeforeMode: 1);
        var clock = new SigningKeyTestClock(fastRetries: true);
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock);
        using var client = Open(host);
        clock.Seconds = 30;

        var login = Task.Run(() => ApiFixture.RequestTokenAsync(client, "fixture@example.invalid", "password"), Ct);
        try
        {
            await vault.ReadStarted.Task.WaitAsync(Wait, Ct);
            var prompt = TimeSpan.FromSeconds(10);
            using var response = await login.WaitAsync(prompt, Ct);
            ExpectUnavailable(response);
            using var duringRead = await ApiFixture.RequestTokenAsync(client, "fixture@example.invalid", "password")
                .WaitAsync(prompt, Ct);
            ExpectUnavailable(duringRead);
            await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable).WaitAsync(prompt, Ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/user/getcurrentuser");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-token");
            using var bearer = await client.SendAsync(request, Ct).WaitAsync(prompt, Ct);
            ExpectUnavailable(bearer);
            Assert.Equal(2, vault.Attempts);
        }
        finally
        {
            vault.ReleaseRead();
            using var response = await login.WaitAsync(Wait, Ct);
        }
    }

    [Fact]
    public async Task RetryCancelsAtItsDeadlineAndRecoversOnTheNextTry()
    {
        using var vault = new OfflineVault("hang", TimeSpan.FromSeconds(30), retries: 0, failuresBeforeMode: 1);
        var clock = new SigningKeyTestClock();
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock);
        using var client = Open(host);

        await clock.FireRetry();
        await vault.ReadStarted.Task.WaitAsync(Wait, Ct);
        await clock.Fire(TimeSpan.FromSeconds(15));
        await vault.ReadCancelled.Task.WaitAsync(Wait, Ct);
        vault.Mode = "healthy";
        await clock.FireRetry();
        await KeyWorker(host).WaitAsync(Wait, Ct);

        Assert.Equal(3, vault.Attempts);
        await Expect(client, "/ready", HttpStatusCode.OK);
    }

    [Fact]
    public async Task ShutdownCancelsTheInProgressRead()
    {
        using var vault = new OfflineVault("hang", TimeSpan.FromSeconds(30), retries: 0, failuresBeforeMode: 1);
        var clock = new SigningKeyTestClock();
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock);
        using var client = Open(host);

        await clock.FireRetry();
        await vault.ReadStarted.Task.WaitAsync(Wait, Ct);
        await host.DisposeAsync().AsTask().WaitAsync(Wait, Ct);

        Assert.True(vault.ReadCancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(2, vault.Attempts);
        Assert.False(clock.HasPendingTimers);
    }

    [Fact]
    public async Task UnexpectedRetryFailureIsLoggedAndRetried()
    {
        using var vault = new OfflineVault("unexpected", retries: 0, failuresBeforeMode: 1);
        var clock = new SigningKeyTestClock();
        using var logs = new AccountTestLogs();
        await using var factory = CreateFactory();
        await using var host = WithClock(factory, clock, logs);
        using var client = Open(host);

        await clock.FireRetry();
        var nextRetry = await clock.TakeTimer(TimeSpan.FromSeconds(5));
        var failure = Assert.Single(logs.Entries, entry => entry.Message.Contains(nameof(FormatException)));
        Assert.Equal(LogLevel.Error, failure.Level);
        Assert.DoesNotContain("Unexpected fixture detail.", failure.Message);
        Assert.Null(failure.Error);
        vault.Mode = "healthy";
        nextRetry.Fire();
        await KeyWorker(host).WaitAsync(Wait, Ct);

        Assert.Equal(3, vault.Attempts);
        await Expect(client, "/ready", HttpStatusCode.OK);
    }

    private static WebApplicationFactory<Program> WithClock(TaskFocusApiFactory factory, TimeProvider clock,
        AccountTestLogs? logs = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(clock);
            services.Remove(services.Single(service => service.ImplementationType == typeof(EmailProjectionWorker)));
            if (logs is not null) services.AddLogging(logging => logging.AddProvider(logs));
        }));

    internal static Task KeyWorker(WebApplicationFactory<Program> host) =>
        Assert.IsAssignableFrom<BackgroundService>(host.Services.GetServices<IHostedService>()
            .Single(service => service.GetType() == typeof(VersionedJwtKeys))).ExecuteTask!;

    private static TaskFocusApiFactory CreateFactory() => new(string.Empty, string.Empty,
        settings: new Dictionary<string, string?>
        {
            ["SignIn:Enabled"] = "true",
            ["SessionValidation:ReadinessKey"] = "fixture-readiness",
            ["SessionValidation:ActiveKeyId"] = "fixture",
            ["SessionValidation:Keys:fixture:Version"] = "fixture-version",
            ["AzureKeyVaultUrl"] = "https://vault.example.invalid"
        });

    private static HttpClient Open(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task Expect(HttpClient client, string path, HttpStatusCode status)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (path == "/ready") request.Headers.Add("X-Readiness-Key", "fixture-readiness");
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(status, response.StatusCode);
        if (path == "/ready") Assert.Null(response.Headers.RetryAfter);
    }

    private static void ExpectUnavailable(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
    }

    private sealed class OfflineVault : HttpMessageHandler
    {
        private readonly ClientOptions _defaults = ClientOptions.Default;
        private readonly HttpPipelineTransport _transport;
        private readonly TimeSpan _timeout, _delay, _maxDelay;
        private readonly int _retries, _failuresBeforeMode;
        private readonly HttpClient _client;
        private readonly ManualResetEventSlim _release = new();
        private int _attempts;

        internal string Mode { get; set; }
        internal int Attempts => Volatile.Read(ref _attempts);
        internal TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ReleaseRead() => _release.Set();

        internal OfflineVault(string mode, TimeSpan? networkTimeout = null, int retries = 3, int failuresBeforeMode = 0)
        {
            Mode = mode;
            _failuresBeforeMode = failuresBeforeMode;
            _transport = _defaults.Transport;
            _timeout = _defaults.Retry.NetworkTimeout;
            _delay = _defaults.Retry.Delay;
            _maxDelay = _defaults.Retry.MaxDelay;
            _retries = _defaults.Retry.MaxRetries;
            _client = new HttpClient(this, disposeHandler: false);
            _defaults.Transport = new HttpClientTransport(_client);
            _defaults.Retry.NetworkTimeout = networkTimeout ?? TimeSpan.FromMilliseconds(75);
            _defaults.Retry.Delay = TimeSpan.FromMilliseconds(1);
            _defaults.Retry.MaxDelay = TimeSpan.FromMilliseconds(2);
            _defaults.Retry.MaxRetries = retries;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var mode = Interlocked.Increment(ref _attempts) <= _failuresBeforeMode ? "unavailable" : Mode;
            if (mode == "transport") throw new HttpRequestException("Fixture transport unavailable.");
            if (mode == "unexpected") throw new FormatException("Unexpected fixture detail.");
            if (mode == "hang")
            {
                ReadStarted.TrySetResult();
                try { _release.Wait(cancellationToken); }
                catch (OperationCanceledException)
                {
                    ReadCancelled.TrySetResult();
                    throw;
                }
            }
            if (mode is "timeout" or "slow")
            {
                var delay = mode == "slow" ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(1);
                cancellationToken.WaitHandle.WaitOne(delay);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return mode == "healthy"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"value":"fixture-signing-material-greater-than-32-bytes","id":"https://vault.example.invalid/secrets/JwtSecurityKey/fixture-version"}
                        """, System.Text.Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _defaults.Transport = _transport;
                _defaults.Retry.NetworkTimeout = _timeout;
                _defaults.Retry.Delay = _delay;
                _defaults.Retry.MaxDelay = _maxDelay;
                _defaults.Retry.MaxRetries = _retries;
                _client.Dispose();
                _release.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

internal sealed class SigningKeyTestClock(bool fastRetries = false) : TimeProvider
{
    private readonly Channel<TestTimer> _timers = Channel.CreateUnbounded<TestTimer>();
    private int _timersCreated;
    internal long Seconds { get; set; }
    internal bool ExpireOnUtcRead { get; init; }
    internal bool DeadlineExpired { get; private set; }
    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => Seconds;

    public override DateTimeOffset GetUtcNow()
    {
        if (ExpireOnUtcRead && _timers.Reader.TryRead(out var timer))
        {
            timer.Expire();
            DeadlineExpired = true;
        }
        return base.GetUtcNow();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (fastRetries && Interlocked.Increment(ref _timersCreated) > 1 && dueTime == TimeSpan.FromSeconds(5))
            return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(20), period);

        var timer = new TestTimer(callback, state, dueTime);
        _timers.Writer.TryWrite(timer);
        return timer;
    }

    internal bool HasPendingTimers
    {
        get
        {
            while (_timers.Reader.TryRead(out var timer))
                if (!timer.Disposed) return true;
            return false;
        }
    }
    internal Task FireRetry() => Fire(TimeSpan.FromSeconds(5));

    internal async Task Fire(TimeSpan expected) => (await TakeTimer(expected)).Fire();

    internal async Task<TestTimer> TakeTimer(TimeSpan expected)
    {
        TestTimer timer;
        do
        {
            timer = await _timers.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        } while (timer.Disposed || timer.DueTime != expected);
        return timer;
    }

    internal sealed class TestTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private volatile bool _disposed;
        internal bool Disposed => _disposed;
        internal TimeSpan DueTime => dueTime;
        internal void Fire() => ThreadPool.QueueUserWorkItem(_ => Expire());
        internal void Expire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => _disposed = true;
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class AccountTestLogs : ILoggerProvider
{
    internal ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Capture(Entries);
    public void Dispose() { }

    private sealed class Capture(ConcurrentQueue<(LogLevel, string, Exception?)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
