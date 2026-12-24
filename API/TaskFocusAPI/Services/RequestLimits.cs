using System.Threading.RateLimiting;
using TaskFocusAPI.Models;

namespace TaskFocusAPI.Services;

internal enum RequestKind { None, Mail, Check }

// on every account request that needs no sign-in
[AttributeUsage(AttributeTargets.Method)]
internal sealed class LimitedAttribute(RequestKind kind) : Attribute
{
    internal RequestKind Kind => kind;
}

internal sealed class RequestLimitOptions
{
    // in an hour
    public int MailPerVisitor { get; set; } = 10;
    public int MailPerAddress { get; set; } = 5;
    public int MailOverall { get; set; } = 100;
    // in five minutes
    public int ChecksPerVisitor { get; set; } = 100;
}

internal static class RequestLimits
{
    internal static readonly Response TooMany = new()
    {
        Status = "Error", Message = "There have been too many attempts. Please wait and try again."
    };

    internal static void AddRequestLimits(this IServiceCollection services, IConfiguration configuration)
    {
        var limits = configuration.GetSection("RequestLimits").Get<RequestLimitOptions>() ?? new();
        var hour = TimeSpan.FromHours(1);
        services.AddSingleton(new MailLimit(limits.MailPerAddress, hour));
        services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                Limit(DemoRequests.IsStart, 3, hour, perVisitor: true),
                Limit(DemoRequests.IsStart, 20, hour, perVisitor: false),
                Limit(Is(RequestKind.Mail), limits.MailPerVisitor, hour, perVisitor: true),
                Limit(Is(RequestKind.Mail), limits.MailOverall, hour, perVisitor: false),
                Limit(Is(RequestKind.Check), limits.ChecksPerVisitor, TimeSpan.FromMinutes(5), perVisitor: true));
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, ct) => new ValueTask(context.HttpContext.GetEndpoint() is { } endpoint && DemoRequests.IsStart(endpoint)
                ? context.HttpContext.Response.WriteAsync(DemoWorkspaces.Busy, ct)
                : context.HttpContext.Response.WriteAsJsonAsync(TooMany, ct));
        });
    }

    private static Func<Endpoint, bool> Is(RequestKind kind) => endpoint => endpoint.Metadata.GetMetadata<LimitedAttribute>()?.Kind == kind;

    private static PartitionedRateLimiter<HttpContext> Limit(Func<Endpoint, bool> applies, int permits, TimeSpan window, bool perVisitor) =>
        PartitionedRateLimiter.Create<HttpContext, string>(context => context.GetEndpoint() is { } endpoint && applies(endpoint)
            ? Window(perVisitor ? VisitorAddress(context) : "everyone", permits, window)
            : RateLimitPartition.GetNoLimiter(string.Empty));

    internal static RateLimitPartition<string> Window(string key, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window });

    // App Service's .NET images have the framework move the visitor's address here from X-Forwarded-For;
    // what is left in that header is whatever the visitor sent
    private static string VisitorAddress(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}

// how much mail can be asked for to one address, whoever asks, and how many address changes one account can ask for
internal sealed class MailLimit(int permits, TimeSpan window) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter =
        PartitionedRateLimiter.Create<string, string>(address => RequestLimits.Window(address, permits, window));

    internal bool Allows(string recipient)
    {
        using var lease = _limiter.AttemptAcquire(recipient);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
