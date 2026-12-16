using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Security.Claims;

namespace TaskFocusAPI.Services;

internal sealed class SessionBearerEvents(AccountSessions sessions, VersionedJwtKeys keys) : JwtBearerEvents
{
    private static readonly object Unavailable = new();

    public override Task MessageReceived(MessageReceivedContext context)
    {
        if (context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && !sessions.KeysAvailable)
        {
            context.HttpContext.Items[Unavailable] = true;
            context.Fail("Signing keys are unavailable.");
        }
        return Task.CompletedTask;
    }

    public override async Task TokenValidated(TokenValidatedContext context)
    {
        try
        {
            var identity = (ClaimsIdentity)context.Principal!.Identity!;
            var account = await sessions.ValidateAsync(identity, context.HttpContext.RequestAborted);
            if (account is null || !keys.Resolve(context.SecurityToken.SigningKey?.KeyId).Any())
            {
                context.Fail("The account session is no longer current.");
                return;
            }

            foreach (var claim in identity.FindAll(identity.RoleClaimType).ToArray()) identity.RemoveClaim(claim);
            identity.AddClaims(account.Roles.Select(role => new Claim(identity.RoleClaimType, role)));
            context.HttpContext.Features.Set(account);
        }
        catch (Exception error) when (AccountSessions.IsStoreFailure(error))
        {
            sessions.ReportStoreFailure(error, context.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
            context.HttpContext.Items[Unavailable] = true;
            context.Fail("The account store is unavailable.");
        }
    }

    public override Task Challenge(JwtBearerChallengeContext context)
    {
        if (context.HttpContext.Items.ContainsKey(Unavailable))
        {
            context.HandleResponse();
            AccountSessions.RetryLater(context.Response);
        }
        return Task.CompletedTask;
    }
}
