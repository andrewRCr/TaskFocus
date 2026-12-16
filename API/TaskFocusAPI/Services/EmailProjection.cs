using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;

namespace TaskFocusAPI.Services;

public sealed record PendingProfileEmail(string UserId, string Email, long Revision);

public sealed class EmailProjection(ApplicationDbContext db, IUserData data, ILogger<EmailProjection> logger)
{
    public async Task<bool> CommitAsync(string id, Func<IdentityUser, Task<bool>> saveAddress, CancellationToken ct)
    {
        PendingProfileEmail work;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            // the checked Identity write and queue replacement share the per-account lock
            var user = await db.LockUserAsync(id, ct);
            if (user is null || !await saveAddress(user) || user.Email is not string email) return false;

            var revisions = await db.Database.SqlQuery<long>($"""
                DELETE dbo.ProfileEmailQueue WHERE UserId = {id};
                INSERT dbo.ProfileEmailQueue (UserId, Email) OUTPUT inserted.Revision VALUES ({id}, {email});
                """).ToListAsync(ct);
            work = new(id, email, revisions.Single());
            await transaction.CommitAsync(ct);
        }

        try { await DeliverAsync(work, ct); }
        catch (SqlException ex) { logger.LogWarning("Could not finish profile email delivery (SQL {Number}).", ex.Number); }
        return true;
    }

    public async Task TickAsync(CancellationToken ct)
    {
        var batch = await db.Database.SqlQueryRaw<PendingProfileEmail>("""
            SELECT TOP (8) UserId, Email, Revision FROM dbo.ProfileEmailQueue
            WHERE DueAt <= SYSUTCDATETIME() ORDER BY DueAt, Revision
            """).ToListAsync(ct);
        foreach (var work in batch) await DeliverAsync(work, ct);
    }

    public async Task DeliverAsync(PendingProfileEmail work, CancellationToken ct)
    {
        bool applied = false;
        try { applied = await data.ProjectEmailAsync(work.UserId, work.Email, work.Revision, ct); }
        catch (SqlException ex) { logger.LogWarning("Could not project profile email (SQL {Number}).", ex.Number); }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Could not project profile email ({FailureType}).", ex.GetType().Name);
        }

        if (applied)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE dbo.ProfileEmailQueue WHERE UserId = {work.UserId} AND Revision = {work.Revision}
                """, ct);
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.ProfileEmailQueue
                SET DueAt = DATEADD(second, RetrySeconds, SYSUTCDATETIME()),
                    RetrySeconds = CASE WHEN RetrySeconds < 160 THEN RetrySeconds * 2 ELSE RetrySeconds END
                WHERE UserId = {work.UserId} AND Revision = {work.Revision}
                """, ct);
        }
    }
}

internal sealed class EmailProjectionWorker(IServiceScopeFactory scopes, ILogger<EmailProjectionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<EmailProjection>().TickAsync(stoppingToken);
            }
            catch (SqlException ex)
            {
                logger.LogWarning("Could not check pending profile email updates (SQL {Number}).", ex.Number);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException
                || (ex is OperationCanceledException && !stoppingToken.IsCancellationRequested))
            {
                logger.LogWarning("Could not check pending profile email updates ({FailureType}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
