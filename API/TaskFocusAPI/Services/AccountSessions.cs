using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using TaskFocusAPI.Data;

namespace TaskFocusAPI.Services;

internal sealed record ValidatedAccount(string Id, string? Email, IReadOnlyList<string> Roles, string Version)
{
    internal bool Matches(IdentityUser user) => Id == user.Id && Email == user.Email &&
        user.SecurityStamp is { Length: > 0 } stamp && Version == AccountSessions.CredentialVersion(stamp);
}

internal sealed class AccountSessions(ApplicationDbContext db, UserManager<IdentityUser> users,
    VersionedJwtKeys keys, TimeProvider clock, ILogger<AccountSessions> logger)
{
    private const string VersionClaim = "credential_version";
    internal bool KeysAvailable => keys.IsAvailable;

    internal async Task<string?> IssueAsync(IdentityUser verified, string username, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = await db.LockUserAsync(verified.Id, ct);
        if (current is null || current.ConcurrencyStamp != verified.ConcurrencyStamp ||
            current.SecurityStamp != verified.SecurityStamp || current.PasswordHash != verified.PasswordHash ||
            current.Email != verified.Email || !current.EmailConfirmed || current.TwoFactorEnabled ||
            (current.LockoutEnabled && current.LockoutEnd > clock.GetUtcNow()))
            return null;

        if (string.IsNullOrWhiteSpace(current.SecurityStamp) && !(await users.UpdateSecurityStampAsync(current)).Succeeded)
            return null;

        var roles = await users.GetRolesAsync(current);
        await transaction.CommitAsync(ct);

        Claim[] claims = [new(ClaimTypes.Name, username), new(ClaimTypes.NameIdentifier, current.Id),
            new(VersionClaim, CredentialVersion(current.SecurityStamp!)),
            .. roles.Select(role => new Claim(ClaimTypes.Role, role))];
        return keys.Issue(claims);
    }

    internal async Task<ValidatedAccount?> ValidateAsync(ClaimsIdentity principal, CancellationToken ct)
    {
        var subjects = principal.FindAll(ClaimTypes.NameIdentifier).ToArray();
        var versions = principal.FindAll(VersionClaim).ToArray();
        if (subjects.Length != 1 || string.IsNullOrEmpty(subjects[0].Value) || versions.Length != 1) return null;
        var id = subjects[0].Value;

        // read the stamp and role membership at the same point in the Auth transaction order
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var account = await db.Users.AsNoTracking().Where(user => user.Id == id && user.EmailConfirmed)
            .Select(user => new
            {
                user.Id, user.Email, user.SecurityStamp,
                Roles = (from membership in db.UserRoles
                         join role in db.Roles on membership.RoleId equals role.Id
                         where membership.UserId == user.Id && role.Name != null
                         select role.Name).ToArray()
            }).SingleOrDefaultAsync(ct);
        await transaction.CommitAsync(ct);

        if (account is null || account.Id != id || string.IsNullOrWhiteSpace(account.SecurityStamp) ||
            CredentialVersion(account.SecurityStamp) != versions[0].Value ||
            !account.Roles.ToHashSet(StringComparer.Ordinal).SetEquals(principal.FindAll(principal.RoleClaimType).Select(role => role.Value)))
            return null;

        return new ValidatedAccount(account.Id, account.Email, account.Roles, versions[0].Value);
    }

    internal static string CredentialVersion(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    internal static bool IsStoreFailure(Exception error) =>
        error is SqlException or DbUpdateException { InnerException: SqlException } or InvalidOperationException { Source: "Microsoft.Data.SqlClient" } ||
        // EF wraps a failure that it expects to pass
        error is InvalidOperationException { Source: "Microsoft.EntityFrameworkCore.SqlServer", InnerException: { } cause } && IsStoreFailure(cause);

    // the kind of failure and the database's number for it, without the message
    internal static string FailureType(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
            if (cause is SqlException sql) return $"{nameof(SqlException)}, SQL {sql.Number}";
        return error.GetBaseException().GetType().Name;
    }

    internal void ReportStoreFailure(Exception error, string? accountId = null) =>
        logger.LogError("Could not read or update the account session for account {AccountId} ({FailureType}).",
            accountId, FailureType(error));

    internal static void RetryLater(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        response.Headers.RetryAfter = "30";
    }
}
