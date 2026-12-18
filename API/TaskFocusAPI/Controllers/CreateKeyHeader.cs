namespace TaskFocusAPI.Controllers;

internal static class CreateKeyHeader
{
    internal static bool TryRead(HttpRequest request, out Guid? key)
    {
        key = null;
        if (!request.Headers.TryGetValue("Idempotency-Key", out var value)) return true;
        if (!Guid.TryParse(value, out var parsed)) return false;
        key = parsed;
        return true;
    }
}
