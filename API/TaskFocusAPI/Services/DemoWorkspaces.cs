using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;

namespace TaskFocusAPI.Services;

internal sealed record DemoStart(DateOnly? Date);

internal sealed partial class DemoWorkspaces(ApplicationDbContext db, UserManager<IdentityUser> users,
    Registration registration, ISqlDataAccess sql, TimeProvider clock, ILogger<DemoWorkspaces> logger)
{
    internal const string Busy = "The demo is busy. Try again later.";
    private const string StartFormat = "yyyyMMddHHmmss";
    // a visitor may type these into the desktop app, so no look-alikes
    private const string Readable = "abcdefghjkmnpqrstuvwxyz23456789";

    [GeneratedRegex(@"\Ademo-([0-9]{14})-[0-9a-f]{32}\z")]
    private static partial Regex DemoId();

    internal static DateTimeOffset? StartedAt(string? id) =>
        id is not null && DemoId().Match(id) is { Success: true } match &&
        DateTimeOffset.TryParseExact(match.Groups[1].Value, StartFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var start) ? start : null;

    private Task<List<string>> Candidates(CancellationToken ct) =>
        db.Users.Where(user => user.Id.StartsWith("demo-")).Select(user => user.Id).ToListAsync(ct);

    internal async Task<IResult> StartAsync(DemoStart request, HttpContext context)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (request.Date is not { } date || Math.Abs(date.DayNumber - today.DayNumber) > 1)
            return Results.BadRequest();

        var email = $"demo-{RandomNumberGenerator.GetString(Readable, 8)}@demo.invalid";
        // the prefix meets the password rules
        var password = "Demo-1" + RandomNumberGenerator.GetString(Readable, 12);
        var user = new IdentityUser(email)
        {
            Id = $"demo-{now.ToString(StartFormat, CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}",
            Email = email,
            EmailConfirmed = true
        };
        try
        {
            if ((await Candidates(context.RequestAborted)).Count(id => StartedAt(id) is not null) >= 100)
                return Results.Text(Busy, statusCode: StatusCodes.Status429TooManyRequests);

            await using var transaction = await db.Database.BeginTransactionAsync();
            if (!await registration.CreateUserWithRoleAsync(user, password)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            await transaction.CommitAsync();
        }
        catch (Exception error) when (AccountSessions.IsStoreFailure(error))
        {
            logger.LogWarning("Could not create a demo account ({FailureType}).", error.GetBaseException().GetType().Name);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try { await SeedWorkspaceAsync(user.Id, email, date, now); }
        catch (Exception error)
        {
            logger.LogWarning("Could not create demo workspace {AccountId} ({FailureType}).", user.Id, error.GetType().Name);
            try
            {
                // the workspace may have been saved even if the answer got lost
                await sql.SaveDataAsync("dbo.spUser_DeleteDemo", new { user.Id }, "TaskFocusData");
                if (!(await users.DeleteAsync(user)).Succeeded)
                    logger.LogWarning("Could not remove demo account {AccountId}.", user.Id);
            }
            catch (Exception deleteError)
            {
                logger.LogWarning("Could not remove demo account {AccountId} ({FailureType}).", user.Id, deleteError.GetType().Name);
            }
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { email, password });
    }

    private async Task SeedWorkspaceAsync(string userId, string email, DateOnly date, DateTimeOffset now)
    {
        using var stream = typeof(DemoWorkspaces).Assembly.GetManifestResourceStream("TaskFocusAPI.demo-seed.json")!;
        var seed = JsonSerializer.Deserialize<Seed>(stream, JsonSerializerOptions.Web)!;
        try
        {
            await sql.StartTransactionAsync("TaskFocusData");
            await sql.SaveDataInTransactionAsync("dbo.spUser_EnsureProfile", new { Id = userId, FirstName = "Demo", LastName = "User", Email = email });
            var contexts = new Dictionary<string, int>();
            for (var index = 0; index < seed.Contexts.Length; index++)
            {
                var item = seed.Contexts[index];
                contexts.Add(item.Key, (await sql.LoadDataInTransactionAsync<int, object>(
                    "dbo.spContext_Insert", new { UserId = userId, ContextName = item.Name, OrderIndex = index,
                        ClientLastUpdated = now, ServerLastUpdated = now })).Single());
            }
            var projects = new Dictionary<string, int>();
            for (var index = 0; index < seed.Projects.Length; index++)
            {
                var item = seed.Projects[index];
                projects.Add(item.Key, (await sql.LoadDataInTransactionAsync<int, object>(
                    "dbo.spProject_Insert", new { UserId = userId, ProjectName = item.Name, OrderIndex = index,
                        ClientLastUpdated = now, ServerLastUpdated = now })).Single());
            }
            foreach (var task in seed.Tasks)
            {
                await sql.SaveDataInTransactionAsync("dbo.spTask_Insert", new
                {
                    UserId = userId, TaskName = task.Title, task.Starred, task.Completed, CleanedUp = false,
                    ContextId = task.Context is { } context ? contexts[context] : (int?)null,
                    ProjectId = task.Project is { } project ? projects[project] : (int?)null,
                    DueDate = Midnight(task.DueDays), DateCompleted = Midnight(task.CompletedDays),
                    InboxIndex = task.InboxRank, TodayIndex = task.TodayRank,
                    ContextIndex = task.ContextRank, ProjectIndex = task.ProjectRank,
                    ClientLastUpdated = now, ServerLastUpdated = now
                });
            }
            await sql.CommitTransactionAsync();
        }
        finally
        {
            // EnsureProfile may already have rolled back the outer transaction
            sql.Dispose();
        }

        DateTime? Midnight(int? days) => days is int offset ? date.AddDays(offset).ToDateTime(TimeOnly.MinValue) : null;
    }

    internal async Task DeleteExpiredAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddHours(-25);
        foreach (var id in (await Candidates(ct)).Where(id => StartedAt(id) < cutoff))
        {
            try
            {
                db.ChangeTracker.Clear();
                var user = await users.FindByIdAsync(id);
                if (user is null) continue;
                if (user.EmailConfirmed)
                {
                    user.EmailConfirmed = false;
                    if (!(await users.UpdateAsync(user)).Succeeded)
                        throw new InvalidOperationException("Could not unconfirm the account.");
                }

                await sql.SaveDataAsync("dbo.spUser_DeleteDemo", new { Id = id }, "TaskFocusData");
                if (!(await users.DeleteAsync(user)).Succeeded)
                    throw new InvalidOperationException("Could not delete the account.");
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Could not delete demo workspace {AccountId} ({FailureType}).", id, error.GetType().Name);
            }
        }
    }

    private sealed record Seed(SeedList[] Contexts, SeedList[] Projects, SeedTask[] Tasks);
    private sealed record SeedList(string Key, string Name);
    private sealed record SeedTask(string Title, string? Project, string? Context, bool Starred, bool Completed,
        int? DueDays, int? CompletedDays, int? InboxRank, int? TodayRank, int? ContextRank, int? ProjectRank);
}

internal sealed class DemoCleanupWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<DemoCleanupWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // soon after a start, then hourly: restarts less than an hour apart would otherwise keep putting it off
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            timer.Period = TimeSpan.FromHours(1);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<DemoWorkspaces>().DeleteExpiredAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not check for expired demo workspaces ({FailureType}).", error.GetType().Name);
            }
        }
    }
}
