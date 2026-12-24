using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.Models;
using TaskFocusAPI.Library.Utilities;

namespace TaskFocusAPI.Services;

internal enum EmailSendResult { Invalid, Sent, Wait, TooMany, Unavailable }

internal sealed class EmailChangeService(ApplicationDbContext db, UserManager<IdentityUser> users,
    EmailProjection projection, IDataProtectionProvider protection, IEmailSender mail, MailLimit mailLimit, TimeProvider clock,
    ILogger<EmailChangeService> logger, [FromKeyedServices("AppUrl")] string appUrl)
{
    private const string Provider = "TaskFocus.EmailChange";
    private const string RequestName = "Pending";
    private const string Approve = "approve";
    private const string Confirm = "confirm";
    private static readonly TimeSpan ResendDelay = TimeSpan.FromMinutes(1);

    private sealed record Proof(Guid RequestId, string UserId, string Current, string Stamp,
        string Destination, string Normalized, DateTimeOffset Expires);
    private sealed record Pending(Proof Binding, DateTimeOffset? FirstSent = null, DateTimeOffset? FinalSentAt = null);

    internal async Task<EmailSendResult> RequestAsync(ValidatedAccount session, string? address, bool resend, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 256 || !new EmailAddressAttribute().IsValid(address) ||
            address != address.Trim() || users.Options.User.AllowedUserNameCharacters is { Length: > 0 } allowed &&
                address.Any(character => !allowed.Contains(character)))
            return EmailSendResult.Invalid;

        var normalized = users.NormalizeEmail(address)!;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // keep replacements behind the first send until its acceptance has been saved
        var user = await db.LockUserAsync(session.Id, ct);
        if (user is not { EmailConfirmed: true, Email: { Length: > 0 }, SecurityStamp: { Length: > 0 } } ||
            !session.Matches(user) || user.NormalizedEmail == normalized)
            return EmailSendResult.Invalid;

        var row = await LoadAsync(user.Id, ct);
        var pending = Read(row);
        if (pending is null || !IsCurrent(pending.Binding, user) || pending.Binding.Destination != address ||
            pending.Binding.Normalized != normalized)
        {
            if (resend) return EmailSendResult.Invalid;
            pending = new(new(Guid.NewGuid(), user.Id, user.Email, user.SecurityStamp, address, normalized,
                clock.GetUtcNow().AddHours(10)));
        }
        else if (pending.FirstSent is { } sent)
        {
            if (!resend) return EmailSendResult.Sent;
            if (clock.GetUtcNow() - sent < ResendDelay) return EmailSendResult.Wait;
        }

        if (await IsTakenAsync(normalized, ct)) return EmailSendResult.Invalid;
        if (!mailLimit.Allows(user.Id)) return EmailSendResult.TooMany;

        var accepted = await SendAsync(pending.Binding, Approve, user.Email, ct);
        if (accepted) pending = pending with { FirstSent = clock.GetUtcNow() };
        if (row is null)
        {
            row = new() { UserId = user.Id, LoginProvider = Provider, Name = RequestName };
            db.UserTokens.Add(row);
        }
        row.Value = JsonSerializer.Serialize(pending);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return accepted ? EmailSendResult.Sent : EmailSendResult.Unavailable;
    }

    internal async Task<EmailSendResult> ApproveAsync(string token, CancellationToken ct)
    {
        if (Decode(token, Approve) is not { } proof) return EmailSendResult.Invalid;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await db.LockUserAsync(proof.UserId, ct);
        var row = await LoadAsync(proof.UserId, ct);
        var pending = Read(row);
        if (!CanApply(proof, user, pending)) return EmailSendResult.Invalid;
        if (pending!.FinalSentAt is { } sent && clock.GetUtcNow() - sent < ResendDelay)
            return EmailSendResult.Sent;
        if (!mailLimit.Allows(proof.Normalized)) return EmailSendResult.TooMany;
        if (!await SendAsync(proof, Confirm, proof.Destination, ct)) return EmailSendResult.Unavailable;
        row!.Value = JsonSerializer.Serialize(pending with { FinalSentAt = clock.GetUtcNow() });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return EmailSendResult.Sent;
    }

    internal async Task<bool> CheckAsync(string token, ValidatedAccount? session, CancellationToken ct)
    {
        if (session is null || Decode(token, Confirm) is not { } proof || session.Id != proof.UserId)
            return false;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == proof.UserId, ct);
        return user is not null && session.Matches(user) && CanApply(proof, user, Read(await LoadAsync(user.Id, ct)))
            && !await IsTakenAsync(proof.Normalized, ct);
    }

    internal async Task<bool?> CompleteAsync(string token, ValidatedAccount? session, CancellationToken ct)
    {
        if (Decode(token, Confirm) is not { } proof) return null;
        bool matches = false;
        try
        {
            var committed = await projection.CommitAsync(proof.UserId, async user =>
            {
                var row = await LoadAsync(user.Id, ct);
                if (!CanApply(proof, user, Read(row)) || await IsTakenAsync(proof.Normalized, ct, locked: true))
                    return false;
                matches = session?.Matches(user) == true;
                user.UserName = user.Email = proof.Destination;
                user.EmailConfirmed = true;
                db.UserTokens.Remove(row!);
                return (await users.UpdateSecurityStampAsync(user)).Succeeded;
            }, ct);
            return committed ? matches : null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            logger.LogWarning("Could not confirm address for user {UserId} (duplicate key).", proof.UserId);
            return null;
        }
    }

    internal async Task<bool> IsTakenAsync(string normalized, CancellationToken ct, bool locked = false)
    {
        var source = locked
            ? db.Users.FromSqlRaw("SELECT * FROM dbo.AspNetUsers WITH (UPDLOCK, HOLDLOCK)")
            : db.Users;
        return await source.AnyAsync(user => user.NormalizedEmail == normalized || user.NormalizedUserName == normalized, ct);
    }

    private bool CanApply(Proof proof, IdentityUser? user, Pending? pending) =>
        user is not null && pending is { FirstSent: not null } && pending.Binding == proof && IsCurrent(proof, user);

    private bool IsCurrent(Proof proof, IdentityUser user) => proof.UserId == user.Id && user.EmailConfirmed &&
        proof.Current == user.Email && proof.Stamp == user.SecurityStamp && clock.GetUtcNow() < proof.Expires;

    private ValueTask<IdentityUserToken<string>?> LoadAsync(string id, CancellationToken ct) =>
        db.UserTokens.FindAsync([id, Provider, RequestName], ct);

    private static Pending? Read(IdentityUserToken<string>? row) =>
        row?.Value is string saved ? JsonSerializer.Deserialize<Pending>(saved) : null;

    private IDataProtector Protector(string step) => protection.CreateProtector(Provider, "v1", step);

    private Proof? Decode(string token, string step)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try { return JsonSerializer.Deserialize<Proof>(Protector(step).Unprotect(token)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException) { return null; }
    }

    private async Task<bool> SendAsync(Proof proof, string step, string recipient, CancellationToken ct)
    {
        var token = Protector(step).Protect(JsonSerializer.Serialize(proof));
        // fragments keep proof values out of HTTP request URLs
        var url = HtmlEncoder.Default.Encode($"{appUrl}/unconfirmedupdatedemail#step={step}&proof={token}");
        var subject = step == Approve ? "Approve your email change" : "Confirm your new email address";
        var text = step == Approve
            ? $"Approve the change to {HtmlEncoder.Default.Encode(proof.Destination)}."
            : "Confirm this address to complete your email change.";
        try
        {
            await mail.SendEmailAsync(new UserModel { Id = proof.UserId, Email = recipient }, subject,
                $"<p>{text}</p><p><a href='{url}'>{subject}</a></p>");
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not send email change mail ({FailureType}).", ex.GetType().Name);
            return false;
        }
    }
}
