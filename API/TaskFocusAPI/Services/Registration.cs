using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Models;

namespace TaskFocusAPI.Services;

public sealed class RegistrationOptions
{
    public bool Enabled { get; set; }
}

public sealed class Registration(ApplicationDbContext db, UserManager<IdentityUser> users, IUserData data,
    IOptions<RegistrationOptions> options, ILogger<Registration> logger)
{
    private const string Provider = "TaskFocus.Registration";
    private const string Pending = "Profile";

    public bool Enabled => options.Value.Enabled;

    internal async Task<bool> CreateUserWithRoleAsync(IdentityUser user, string password) =>
        (await users.CreateAsync(user, password)).Succeeded && (await users.AddToRoleAsync(user, "User")).Succeeded;

    public async Task<IdentityUser?> CreateAsync(UserRegistrationModel form)
    {
        if (string.IsNullOrWhiteSpace(form.FirstName) || form.FirstName.Length > 50 ||
            string.IsNullOrWhiteSpace(form.LastName) || form.LastName.Length > 50 ||
            string.IsNullOrWhiteSpace(form.Email) || form.Email.Length > 256 ||
            await users.FindByEmailAsync(form.Email) is not null)
        {
            return null;
        }

        var user = new IdentityUser(form.Email) { Email = form.Email };
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            if (!await CreateUserWithRoleAsync(user, form.Password))
            {
                return null;
            }

            db.UserTokens.Add(new IdentityUserToken<string>
            {
                UserId = user.Id, LoginProvider = Provider, Name = Pending,
                Value = JsonSerializer.Serialize(new[] { form.FirstName, form.LastName })
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return user;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            logger.LogWarning("Could not register user {UserId} (duplicate key).", user.Id);
            return null;
        }
    }

    public async Task<bool> ConfirmAsync(IdentityUser user, string token)
    {
        if (!await IsValidAsync(user, token)) return false;
        var pending = await db.UserTokens.FindAsync(user.Id, Provider, Pending);
        if (pending is not null)
        {
            var names = JsonSerializer.Deserialize<string[]>(pending.Value!)!;
            await data.EnsureProfileAsync(user.Id, names[0], names[1], user.Email!);
        }
        else
        {
            if (user.EmailConfirmed) return true;
            if ((await data.GetUserByIdAsync(user.Id)).Count == 0 || await data.GetUserSettingsByIdAsync(user.Id) is null) return false;
        }

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            // Identity checks the proof again and saves against the account's concurrency stamp
            if (pending is not null) db.UserTokens.Remove(pending);
            if ((await users.ConfirmEmailAsync(user, token)).Succeeded)
            {
                await transaction.CommitAsync();
                return true;
            }
        }

        db.ChangeTracker.Clear();
        var current = await users.FindByIdAsync(user.Id);
        return current is { EmailConfirmed: true } && current.Email == user.Email &&
            await IsValidAsync(current, token) && await db.UserTokens.FindAsync(user.Id, Provider, Pending) is null;
    }

    private Task<bool> IsValidAsync(IdentityUser user, string token) =>
        users.VerifyUserTokenAsync(user, users.Options.Tokens.EmailConfirmationTokenProvider, UserManager<IdentityUser>.ConfirmEmailTokenPurpose, token);
}
