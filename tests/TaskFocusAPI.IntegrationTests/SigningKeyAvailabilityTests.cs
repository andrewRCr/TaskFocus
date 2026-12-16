using System.Diagnostics;
using System.Net;
using Azure.Core;
using Azure.Core.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace TaskFocusAPI.IntegrationTests;

[CollectionDefinition(nameof(SigningKeyAvailabilityTests), DisableParallelization = true)]
public sealed class SigningKeyAvailabilityCollection;

[Collection(nameof(SigningKeyAvailabilityTests))]
public sealed class SigningKeyAvailabilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("transport", false)]
    [InlineData("timeout", false)]
    [InlineData("transport", true)]
    [InlineData("timeout", true)]
    public async Task SigningKeyLoadFailurePreservesCooldownAndRecovers(string failure, bool firstLoadReturns503)
    {
        using var vault = new OfflineVault(firstLoadReturns503 ? "unavailable" : failure);
        var clock = new TestClock();
        await using var factory = CreateFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var client = Open(host);

        Assert.Equal(4, vault.Attempts);
        await Expect(client, "/health", HttpStatusCode.OK);
        clock.Seconds = 29;
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(4, vault.Attempts);

        vault.Mode = failure;
        clock.Seconds = 30;
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(8, vault.Attempts);
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(8, vault.Attempts);

        vault.Mode = "healthy";
        clock.Seconds = 59;
        await Expect(client, "/ready", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(8, vault.Attempts);
        clock.Seconds = 60;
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
    }

    private sealed class TestClock : TimeProvider
    {
        internal long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private sealed class OfflineVault : HttpMessageHandler
    {
        private readonly ClientOptions _defaults = ClientOptions.Default;
        private readonly HttpPipelineTransport _transport;
        private readonly TimeSpan _timeout, _delay, _maxDelay;
        private readonly int _retries;
        private readonly HttpClient _client;

        internal string Mode { get; set; }
        internal int Attempts { get; private set; }

        internal OfflineVault(string mode, TimeSpan? networkTimeout = null, int retries = 3)
        {
            Mode = mode;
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
            Attempts++;
            if (Mode == "transport") throw new HttpRequestException("Fixture transport unavailable.");
            if (Mode is "timeout" or "slow")
            {
                var delay = Mode == "slow" ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(1);
                cancellationToken.WaitHandle.WaitOne(delay);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return Mode == "healthy"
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
            }
            base.Dispose(disposing);
        }
    }
}
