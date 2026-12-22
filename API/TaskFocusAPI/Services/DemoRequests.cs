using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;

namespace TaskFocusAPI.Services;

internal static class DemoRequests
{
    internal const string EndpointName = "StartDemo";
    private const int BodyLimit = 64 * 1024;

    internal static void AddLimits(IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(context => Partition(context, perAddress: true)),
            PartitionedRateLimiter.Create<HttpContext, string>(context => Partition(context, perAddress: false)));
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = (context, ct) => new ValueTask(context.HttpContext.Response.WriteAsync(DemoWorkspaces.Busy, ct));
    });

    private static RateLimitPartition<string> Partition(HttpContext context, bool perAddress) =>
        context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == EndpointName
            ? RateLimitPartition.GetFixedWindowLimiter(perAddress ? VisitorAddress(context) : "demo", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = perAddress ? 3 : 20, Window = TimeSpan.FromHours(1)
            })
            : RateLimitPartition.GetNoLimiter(string.Empty);

    // App Service's .NET images have the framework move the visitor's address here from X-Forwarded-For;
    // what is left in that header is whatever the visitor sent
    private static string VisitorAddress(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    internal static async Task LimitBodyAsync(HttpContext context, RequestDelegate next)
    {
        if (DemoWorkspaces.StartedAt(context.User.FindFirstValue(ClaimTypes.NameIdentifier)) is null ||
            context.Features.Get<IHttpMaxRequestBodySizeFeature>() is not { IsReadOnly: false } limit)
        {
            await next(context);
            return;
        }

        limit.MaxRequestBodySize = Math.Min(limit.MaxRequestBodySize ?? BodyLimit, BodyLimit);
        try { await next(context); }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            context.Response.StatusCode = error.StatusCode;
        }
    }
}
