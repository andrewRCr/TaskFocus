using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;

namespace TaskFocusAPI.Services;

internal static class DemoRequests
{
    internal const string EndpointName = "StartDemo";
    private const int BodyLimit = 64 * 1024;

    internal static bool IsStart(Endpoint endpoint) => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == EndpointName;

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
