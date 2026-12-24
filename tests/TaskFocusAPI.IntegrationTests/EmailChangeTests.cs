using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MimeKit;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;
using TaskFocusAPI.Models;
using TaskFocusAPI.Services;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class EmailChangeTests(ApiFixture fixture)
{
    private const string Change = "/api/User/RequestUpdateEmail";
    private const string Approve = "/api/User/ApproveEmailChange";
    private const string Confirm = "/api/User/CompleteEmailChange";
    private const string Check = "/api/User/CheckEmailChangeProof";
    private const string Profile = "/api/User/GetCurrentUser";
    private const string PasswordCheck = "/api/User/CheckPasswordValid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StartupSettingSelectsTheCompleteAccountFlow()
    {
        await using var host = ActiveHost();
        using var client = Open(host);
        var account = await fixture.CreateUserAsync();
        using var legacy = await fixture.CreateAuthenticatedClientAsync(account);
        using var flow = await client.GetAsync("/api/User/EmailChangeFlow", Ct);
        Assert.Equal(HttpStatusCode.OK, flow.StatusCode);
        Assert.Equal("two-inbox", await flow.Content.ReadFromJsonAsync<string>(Ct));
        using var response = await client.GetAsync(Profile, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = legacy.DefaultRequestHeaders.Authorization;
        await Expect(client.GetAsync(Profile, Ct), HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = null;
        var email = ApiFixture.NewEmail();
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/User/Register", Credentials(email), Ct), HttpStatusCode.OK);
        var link = MailLink(host.Emails.Messages.Last(), email);
        var query = QueryHelpers.ParseQuery(link.Query);
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/User/ConfirmEmail",
            new { Email = email, Token = query["token"].ToString() }, Ct), HttpStatusCode.OK);
        await SignIn(client, email);
        await Expect(client.GetAsync("/api/User/GetCurrentUserSettings", Ct), HttpStatusCode.OK);
        Assert.Contains(host.Services.GetServices<IHostedService>(),
            worker => worker.GetType().Name == "EmailProjectionWorker");
    }

    [Fact]
    [Trait("Purpose", "CompatibilityControl")]
    public async Task DefaultStartupKeepsTheExistingMailHandoff()
    {
        using var signedIn = await fixture.CreateAuthenticatedClientAsync();
        var current = (await signedIn.GetFromJsonAsync<UserModel>(Profile, Ct))!;
        var next = ApiFixture.NewEmail();
        await Request(signedIn, current.Id!, next);
        var link = MailLink(fixture.Emails.Messages.Last(), next);
        var token = QueryHelpers.ParseQuery(link.Query)["token"].ToString();
        Assert.NotEmpty(token);
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(signedIn, "/api/User/ConfirmUpdatedEmail",
            new { OldEmail = current.Email, NewEmail = next, Token = token }, Ct), HttpStatusCode.OK);
        var saved = (await fixture.FindIdentityUserAsync(current.Id!))!;
        Assert.Equal((next, next), (saved.Email, saved.UserName));
        await SignIn(signedIn, next);
        Assert.Equal(next, (await signedIn.GetFromJsonAsync<UserModel>(Profile, Ct))!.Email);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultFlowDeclinesAnAddressClaimedAfterTheRequest(bool separateSignInName)
    {
        await using var host = fixture.CreateFactory(settings: new Dictionary<string, string?> { ["SignIn:Enabled"] = "false" });
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        await SignIn(client, account.Email!);
        var next = ApiFixture.NewEmail();
        await Request(client, account.Id, next);
        var link = MailLink(Assert.Single(host.Emails.Messages), next);
        var token = QueryHelpers.ParseQuery(link.Query)["token"].ToString();
        var other = await fixture.CreateUserAsync(email: next);
        if (separateSignInName)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            Assert.True((await users.SetUserNameAsync(other, ApiFixture.NewEmail())).Succeeded);
        }

        using var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/User/ConfirmUpdatedEmail",
            new { OldEmail = account.Email, NewEmail = next, Token = token }, Ct);
        var saved = (await fixture.FindIdentityUserAsync(account.Id))!;
        var owner = (await fixture.FindIdentityUserAsync(other.Id))!;
        Assert.Equal((account.Email, account.UserName, account.SecurityStamp), (saved.Email, saved.UserName, saved.SecurityStamp));
        Assert.Equal((other.Email, other.UserName, other.SecurityStamp), (owner.Email, owner.UserName, owner.SecurityStamp));
        await using var dataScope = host.Services.CreateAsyncScope();
        var profiles = dataScope.ServiceProvider.GetRequiredService<IUserData>();
        Assert.Equal(account.Email, Assert.Single(await profiles.GetUserByIdAsync(account.Id)).Email);
        Assert.Equal(next, Assert.Single(await profiles.GetUserByIdAsync(other.Id)).Email);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task BothInboxesExplicitlyApproveTheChange()
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        using var signedIn = Open(host);
        using var anonymous = Open(host);
        await SignIn(signedIn, account.Email!);
        var next = ApiFixture.NewEmail();
        await Request(signedIn, account.Id, next);
        var first = Assert.Single(host.Emails.Messages);
        Assert.Contains(next, first.HtmlBody);
        var approval = MailLink(first, account.Email!);
        Assert.Equal("approve", LinkValue(approval, "step"));

        await Expect(anonymous.GetAsync(Approve, Ct), HttpStatusCode.MethodNotAllowed);
        Assert.Single(host.Emails.Messages);
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
        await Expect(Post(anonymous, Confirm, LinkValue(approval, "proof")), HttpStatusCode.BadRequest);
        await Expect(Post(anonymous, Approve, LinkValue(approval, "proof")), HttpStatusCode.OK);
        var confirmation = MailLink(host.Emails.Messages.Last(), next);
        Assert.Equal("confirm", LinkValue(confirmation, "step"));
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
        await SignIn(signedIn, account.Email!);
        await Expect(ApiFixture.RequestTokenAsync(anonymous, next, ApiFixture.Password), HttpStatusCode.BadRequest);

        await Expect(anonymous.GetAsync(Confirm, Ct), HttpStatusCode.MethodNotAllowed);
        var result = await Complete(anonymous, confirmation, matches: false);
        Assert.Equal("Success", result.Status);
        var saved = (await fixture.FindIdentityUserAsync(account.Id))!;
        Assert.Equal((next, next, next.ToUpperInvariant(), next.ToUpperInvariant(), true),
            (saved.Email, saved.UserName, saved.NormalizedEmail, saved.NormalizedUserName, saved.EmailConfirmed));
        Assert.NotEqual(account.SecurityStamp, saved.SecurityStamp);
        await Expect(signedIn.GetAsync(Profile, Ct), HttpStatusCode.Unauthorized);
        await Expect(ApiFixture.RequestTokenAsync(anonymous, account.Email!, ApiFixture.Password), HttpStatusCode.BadRequest);
        await SignIn(anonymous, next);
        Assert.Equal(next, (await anonymous.GetFromJsonAsync<UserModel>(Profile, Ct))!.Email);
    }

    [Fact]
    public async Task FirstAndSecondMailCanBeRetriedWithinTheOriginalWindow()
    {
        var clock = new AccountClock();
        await using var factory = ActiveHost();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        var mail = host.Services.GetRequiredService<CapturingEmailSender>();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        var next = ApiFixture.NewEmail();
        mail.FailNext = true;
        await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change, new { account.Id, Email = next }, Ct), HttpStatusCode.ServiceUnavailable);
        Assert.Empty(mail.Messages);
        await Request(client, account.Id, next);
        var approval = Proof(mail.Messages.Last(), account.Email!);

        using (var resend = await HttpClientJsonExtensions.PutAsJsonAsync(client, Change + "?resend=true", new { account.Id, Email = next }, Ct))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, resend.StatusCode);
            Assert.NotNull(resend.Headers.RetryAfter);
        }
        clock.Now += TimeSpan.FromHours(9);
        mail.FailNext = true;
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.ServiceUnavailable);
        Assert.Single(mail.Messages);
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.OK);
        var confirmation = Proof(mail.Messages.Last(), next);
        clock.Now += TimeSpan.FromHours(1);
        await Expect(Post(inbox, Confirm, confirmation), HttpStatusCode.BadRequest);
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.BadRequest);
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
    }

    [Fact]
    public async Task OnlyAnAccountsOwnRequestsCountTowardsItsAddressChanges()
    {
        await using var host = ActiveHost(("MailPerVisitor", 1), ("MailPerAddress", 1), ("MailOverall", 1));
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var other = Open(host);
        await SignIn(client, account.Email!);
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(other, "/api/user/sendpasswordresetemail", new { account.Email }, Ct), HttpStatusCode.OK);
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(other, "/api/user/sendpasswordresetemail", new { account.Email }, Ct), HttpStatusCode.TooManyRequests);

        await Request(client, account.Id, ApiFixture.NewEmail());
        await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change, new { account.Id, Email = ApiFixture.NewEmail() }, Ct), HttpStatusCode.TooManyRequests);
        Assert.Equal(2, host.Emails.Messages.Count);
    }

    [Fact]
    public async Task ANewAddressIsSentSoMuchMailWhoeverAsks()
    {
        await using var host = ActiveHost(("MailPerAddress", 2));
        using var inbox = Open(host);
        var next = ApiFixture.NewEmail();
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests })
        {
            var account = await fixture.CreateUserAsync();
            using var client = Open(host);
            await SignIn(client, account.Email!);
            await Request(client, account.Id, next);
            await Expect(Post(inbox, Approve, Proof(host.Emails.Messages.Last(), account.Email!)), status);
        }
        Assert.Equal(2, host.Emails.Messages.Count(message => message.To.Mailboxes.Single().Address == next));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedConfirmationMailCanBeSentAgain(bool resendApproval)
    {
        var clock = new AccountClock();
        await using var factory = ActiveHost();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        var mail = host.Services.GetRequiredService<CapturingEmailSender>();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        var next = ApiFixture.NewEmail();
        await Request(client, account.Id, next);
        var approval = Proof(mail.Messages.Last(), account.Email!);
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.OK);
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.OK);
        Assert.Equal(2, mail.Messages.Count);

        clock.Now += TimeSpan.FromHours(9);
        if (resendApproval)
        {
            await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change + "?resend=true",
                new { account.Id, Email = next }, Ct), HttpStatusCode.OK);
            approval = Proof(mail.Messages.Last(), account.Email!);
        }
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.OK);
        Assert.Equal(2, mail.Messages.Count(message => message.To.Mailboxes.Single().Address == next));
        var confirmation = Proof(mail.Messages.Last(), next);
        clock.Now += TimeSpan.FromHours(1);
        await Expect(Post(inbox, Confirm, confirmation), HttpStatusCode.BadRequest);
        await Expect(Post(inbox, Approve, approval), HttpStatusCode.BadRequest);
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
    }

    [Fact]
    public async Task ReplacementWaitsForTheCurrentMailAndRetiresItsLink()
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        var first = ApiFixture.NewEmail();
        var later = ApiFixture.NewEmail();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Emails.BeforeSend = async () =>
        {
            if (started.TrySetResult()) await gate.Task.WaitAsync(Ct);
        };
        var initial = Request(client, account.Id, first);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var replacement = Request(client, account.Id, later);
        try
        {
            await Task.Delay(250, Ct);
            Assert.False(replacement.IsCompleted);
        }
        finally
        {
            gate.TrySetResult();
            await Task.WhenAll(initial, replacement);
        }
        var messages = host.Emails.Messages.ToArray();
        Assert.Equal(2, messages.Length);
        await Expect(Post(inbox, Approve, Proof(messages[0], account.Email!)), HttpStatusCode.BadRequest);
        await Expect(Post(inbox, Approve, Proof(messages[1], account.Email!)), HttpStatusCode.OK);
        Assert.Equal(later, Assert.Single(host.Emails.Messages.Last().To.Mailboxes).Address);
    }

    [Fact]
    public async Task ProofCheckIsReadOnlyAndMatchesOnlyTheCurrentAccount()
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        var other = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var different = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        await SignIn(different, other.Email!);
        var next = ApiFixture.NewEmail();
        var link = await ReachConfirmation(host, client, inbox, account, next);
        var proof = LinkValue(link, "proof");

        Assert.True(await Matches(client, proof));
        Assert.False(await Matches(different, proof));
        Assert.False(await Matches(inbox, proof));
        Assert.False(await Matches(client, proof + "changed"));
        Assert.Equal(2, host.Emails.Messages.Count);
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
        await Complete(client, link, matches: true);
        Assert.False(await Matches(client, proof));
        using var lost = await Post(inbox, Confirm, proof);
        Assert.Equal(HttpStatusCode.BadRequest, lost.StatusCode);
        Assert.Contains("new email", (await lost.Content.ReadFromJsonAsync<Response>(Ct))!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(next, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
    }

    [Fact]
    public async Task AnAddressTakenDuringConfirmationRemainsWithItsAccount()
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        string next = ApiFixture.NewEmail();
        var link = await ReachConfirmation(host, client, inbox, account, next);
        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(inbox, "/api/User/Register", Credentials(next.ToUpperInvariant()), Ct), HttpStatusCode.OK);
        await Expect(Post(inbox, Confirm, LinkValue(link, "proof")), HttpStatusCode.BadRequest);
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
    }

    [Fact]
    public async Task CompetingCompletionsCommitOnce()
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        var link = await ReachConfirmation(host, client, inbox, account, ApiFixture.NewEmail());
        var proof = LinkValue(link, "proof");
        var results = await Task.WhenAll(Post(inbox, Confirm, proof), Post(inbox, Confirm, proof));
        try
        {
            Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest }, results.Select(r => r.StatusCode).Order());
        }
        finally
        {
            foreach (var response in results) response.Dispose();
        }
    }

    [Fact]
    public async Task ExistingConfirmationLinkGivesNewRequestGuidance()
    {
        var account = await fixture.CreateUserAsync();
        using var legacy = await fixture.CreateAuthenticatedClientAsync(account);
        var next = ApiFixture.NewEmail();
        await Request(legacy, account.Id, next);
        var token = QueryHelpers.ParseQuery(MailLink(fixture.Emails.Messages.Last(), next).Query)["token"].ToString();
        await using var host = ActiveHost();
        using var inbox = Open(host);
        using var response = await HttpClientJsonExtensions.PostAsJsonAsync(inbox, "/api/User/ConfirmUpdatedEmail",
            new { OldEmail = account.Email, NewEmail = next, Token = token }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("new request", (await response.Content.ReadFromJsonAsync<Response>(Ct))!.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(account.Email, (await fixture.FindIdentityUserAsync(account.Id))!.Email);
    }

    [Theory]
    [InlineData("v1.0.0", false)]
    [InlineData("v1.0.1", false)]
    [InlineData("v1.0.2", true)]
    public async Task ReleasedPasswordRefusalKeepsTheSessionAndLaterEmailRequests(string release, bool flagged)
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var login = Open(host);
        await SignIn(client, account.Email!);
        var before = (await fixture.FindIdentityUserAsync(account.Id))!;
        using var refused = await HttpClientJsonExtensions.PutAsJsonAsync(client, "/api/User/UpdatePassword" + (flagged ? "?reportRejection=true" : ""),
            Credentials(account.Email!, "Different-fixture-password!123"), Ct);
        if (flagged)
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("Forgot password", (await refused.Content.ReadFromJsonAsync<Response>(Ct))!.Message);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Empty(await refused.Content.ReadAsStringAsync(Ct));
            Assert.False(await PasswordVerdict(client, account.Email!, ApiFixture.Password));
            Assert.False(await PasswordVerdict(client, account.Email!, "Incorrect password"));
        }
        var saved = (await fixture.FindIdentityUserAsync(account.Id))!;
        Assert.Equal((before.PasswordHash, before.SecurityStamp, before.AccessFailedCount, before.LockoutEnd),
            (saved.PasswordHash, saved.SecurityStamp, saved.AccessFailedCount, saved.LockoutEnd));
        Assert.Empty(host.Emails.Messages);
        await Expect(client.GetAsync(Profile, Ct), HttpStatusCode.OK);
        Assert.True(await PasswordVerdict(login, account.Email!, ApiFixture.Password));

        var next = ApiFixture.NewEmail();
        await Request(client, account.Id, next);
        await Request(client, account.Id, next);
        Assert.Single(host.Emails.Messages);
        await Request(client, account.Id, ApiFixture.NewEmail());
        Assert.Equal(2, host.Emails.Messages.Count);
        if (release == "v1.0.2")
        {
            await Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, "/api/User/UpdateName",
                new { account.Id, FirstName = "Updated", LastName = "Name" }, Ct), HttpStatusCode.OK);
            Assert.Equal("Updated", (await client.GetFromJsonAsync<UserModel>(Profile, Ct))!.FirstName);
        }
    }

    [Fact]
    public async Task DesktopFollowUpWorksWithoutConsultingTheAccountStore()
    {
        using var database = new LoopbackSqlServer();
        await using var auth = database.CreateConnection();
        await using var data = fixture.CreateDataConnection();
        await using var factory = new TaskFocusApiFactory(auth.ConnectionString, data.ConnectionString, settings: ActiveSettings());
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var worker = services.SingleOrDefault(service => service.ImplementationType?.Name == "EmailProjectionWorker");
            if (worker is not null) services.Remove(worker);
        }));
        using var client = Open(host);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "stale-session");
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(2));
        var login = database.InterruptLoginAsync(reset: true, window.Token, beforeLogin: true);
        Assert.False(await PasswordVerdict(client, ApiFixture.NewEmail(), ApiFixture.Password));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
    }

    [Fact]
    public async Task SignedInAvailabilityChecksTheSignInNameToo()
    {
        var occupied = await fixture.CreateUserAsync();
        var alias = ApiFixture.NewEmail();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE dbo.AspNetUsers SET NormalizedUserName = {alias.ToUpperInvariant()} WHERE Id = {occupied.Id}", Ct);
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync();
        using var client = Open(host);
        using var login = Open(host);
        await SignIn(client, account.Email!);
        async Task<bool> Exists(HttpClient requester)
        {
            using var response = await HttpClientJsonExtensions.PostAsJsonAsync(requester, "/api/User/CheckUserExists", new { Email = alias }, Ct);
            return await response.Content.ReadFromJsonAsync<bool>(Ct);
        }
        Assert.False(await Exists(login));
        Assert.True(await Exists(client));
    }

    [Fact]
    public async Task CommittedEmailIsCanonicalDuringProjectionTransportFailure()
    {
        using var database = new LoopbackSqlServer();
        await using var disconnected = database.CreateConnection();
        await using var host = fixture.CreateFactory(dataConnection: disconnected.ConnectionString, settings: ActiveSettings());
        using var client = Open(host);
        using var inbox = Open(host);
        var account = await fixture.CreateUserAsync();
        await SignIn(client, account.Email!);
        var next = ApiFixture.NewEmail();
        var link = await ReachConfirmation(host, client, inbox, account, next);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(15));
        var dropped = database.InterruptLoginAsync(reset: true, window.Token, beforeLogin: true);
        await Complete(inbox, link, matches: false);
        await dropped;

        await using var factory = ActiveHost();
        await using var readHost = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Remove(services.Single(service => service.ImplementationType == typeof(EmailProjectionWorker)))));
        using var read = Open(readHost);
        await SignIn(read, next);
        await using var inspector = readHost.Services.CreateAsyncScope();
        var inspectData = inspector.ServiceProvider.GetRequiredService<IUserData>();
        Assert.Equal(account.Email, (await inspectData.GetUserByIdAsync(account.Id)).Single().Email);
        Assert.Equal(next, (await read.GetFromJsonAsync<UserModel>(Profile, Ct))!.Email);

        await Expect(HttpClientJsonExtensions.PostAsJsonAsync(inbox, "/api/User/SendPasswordResetEmail", new { Email = next }, Ct), HttpStatusCode.OK);
        MailLink(host.Emails.Messages.Last(), next);
        await SignIn(inbox, next);
        // the approval goes to the address of the signed-in account
        await Request(inbox, account.Id, ApiFixture.NewEmail());
        Proof(host.Emails.Messages.Last(), next);

        await using var restarted = ActiveHost();
        await using var scope = restarted.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        window.CancelAfter(TimeSpan.FromSeconds(25));
        while (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM dbo.ProfileEmailQueue WHERE UserId = {account.Id}
            """).SingleAsync(window.Token) != 0)
            await Task.Delay(250, window.Token);
        Assert.Equal(next, (await scope.ServiceProvider.GetRequiredService<IUserData>().GetUserByIdAsync(account.Id)).Single().Email);
    }

    [Fact]
    public async Task CommittedAddressWaitsForAMissingProfile()
    {
        await using var host = ActiveHost();
        var account = await fixture.CreateUserAsync(createProfile: false);
        using var client = Open(host);
        using var inbox = Open(host);
        await SignIn(client, account.Email!);
        var next = ApiFixture.NewEmail();
        var link = await ReachConfirmation(host, client, inbox, account, next);
        await Complete(inbox, link, matches: false);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(next, await db.Database.SqlQuery<string>($"""
            SELECT Email AS Value FROM dbo.ProfileEmailQueue WHERE UserId = {account.Id}
            """).SingleAsync(Ct));
        var data = scope.ServiceProvider.GetRequiredService<IUserData>();
        await data.CreateUserAsync(new UserModel { Id = account.Id, Email = account.Email, FirstName = "Test", LastName = "Account" });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.ProfileEmailQueue SET DueAt = SYSUTCDATETIME() WHERE UserId = {account.Id}
            """, Ct);
        await scope.ServiceProvider.GetRequiredService<EmailProjection>().TickAsync(Ct);
        Assert.Equal(next, (await data.GetUserByIdAsync(account.Id)).Single().Email);
    }

    [Fact]
    public async Task DuplicateNormalizedAddressesLeaveTheMigrationUnapplied()
    {
        await using var source = fixture.Factory.Services.CreateAsyncScope();
        var original = source.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetConnectionString();
        var connection = new SqlConnectionStringBuilder(original) { InitialCatalog = $"EmailIndex_{Guid.NewGuid():N}" };
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(connection.ConnectionString).Options;
        await using var db = new ApplicationDbContext(options);
        const string baseline = "20261215154200_AddProfileEmailQueue";
        const string migration = "20261216140000_AddUniqueNormalizedEmail";
        const string address = "DUPLICATE@EXAMPLE.INVALID";
        try
        {
            var migrations = db.GetService<IMigrator>();
            await migrations.MigrateAsync(baseline, Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.AspNetUsers (Id, NormalizedEmail, EmailConfirmed, PhoneNumberConfirmed,
                    TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
                VALUES ('first', {address}, 0, 0, 0, 0, 0), ('second', {address}, 0, 0, 0, 0, 0);
                """, Ct);
            var conflict = await Assert.ThrowsAsync<SqlException>(() => migrations.MigrateAsync(migration, Ct));
            Assert.Equal(1505, conflict.Number);
            Assert.Equal(2, await db.Users.CountAsync(user => user.NormalizedEmail == address, Ct));
            Assert.Equal(baseline, (await db.Database.GetAppliedMigrationsAsync(Ct)).Last());
            Assert.Equal(0, await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM sys.indexes WHERE name = 'UniqueNormalizedEmail'
                """).SingleAsync(Ct));
            await db.Database.ExecuteSqlRawAsync("DELETE dbo.AspNetUsers WHERE Id = 'second'", Ct);
            await migrations.MigrateAsync(migration, Ct);
            Assert.Equal(1, await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM sys.indexes WHERE name = 'UniqueNormalizedEmail'
                    AND is_unique = 1 AND has_filter = 1
                """).SingleAsync(Ct));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync(Ct);
        }
    }

    private TaskFocusApiFactory ActiveHost(params (string Name, int Value)[] limits)
    {
        var settings = ActiveSettings();
        foreach (var (name, value) in limits) settings[$"RequestLimits:{name}"] = value.ToString();
        return fixture.CreateFactory(settings: settings);
    }

    private static Dictionary<string, string?> ActiveSettings() => new()
    {
        ["SignIn:Enabled"] = "true",
        ["SessionValidation:ActiveKeyId"] = "email-fixture",
        ["SessionValidation:Keys:email-fixture:Version"] = "email-version",
        ["SessionValidation:KeyMaterial:email-version"] = "fixture-email-signing-material-with-32-bytes"
    };

    private static HttpClient Open(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static UserRegistrationModel Credentials(string address, string password = ApiFixture.Password) =>
        new("Test", "Account", address, password);

    private static async Task SignIn(HttpClient client, string email)
    {
        using var response = await ApiFixture.RequestTokenAsync(client, email, ApiFixture.Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = (await response.Content.ReadFromJsonAsync<ApiFixture.TokenResponse>(Ct))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
    }

    private static Task Request(HttpClient client, string id, string email) =>
        Expect(HttpClientJsonExtensions.PutAsJsonAsync(client, Change, new { Id = id, Email = email }, Ct), HttpStatusCode.OK);

    private static Task<HttpResponseMessage> Post(HttpClient client, string path, string proof) =>
        HttpClientJsonExtensions.PostAsJsonAsync(client, path, new { Proof = proof }, Ct);

    private static async Task Expect(Task<HttpResponseMessage> operation, HttpStatusCode status)
    {
        using var response = await operation;
        Assert.Equal(status, response.StatusCode);
    }

    private static async Task<bool> PasswordVerdict(HttpClient client, string email, string password)
    {
        using var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, PasswordCheck, new { Email = email, Password = password }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<bool>(Ct);
    }

    private static async Task<bool> Matches(HttpClient client, string proof)
    {
        using var response = await Post(client, Check, proof);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<bool>(Ct);
    }

    private static async Task<Completion> Complete(HttpClient client, Uri link, bool matches)
    {
        using var response = await Post(client, Confirm, LinkValue(link, "proof"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var completion = (await response.Content.ReadFromJsonAsync<Completion>(Ct))!;
        Assert.Equal(matches, completion.MatchesSession);
        return completion;
    }

    private static async Task<Uri> ReachConfirmation(TaskFocusApiFactory host, HttpClient client, HttpClient inbox,
        IdentityUser account, string address)
    {
        await Request(client, account.Id, address);
        await Expect(Post(inbox, Approve, Proof(host.Emails.Messages.Last(), account.Email!)), HttpStatusCode.OK);
        return MailLink(host.Emails.Messages.Last(), address);
    }

    private static Uri MailLink(MimeMessage message, string recipient)
    {
        Assert.Equal(recipient, Assert.Single(message.To.Mailboxes).Address);
        var href = Regex.Match(Assert.IsType<string>(message.HtmlBody), "href='([^']*)'");
        Assert.True(href.Success);
        return new Uri(WebUtility.HtmlDecode(href.Groups[1].Value));
    }

    private static string LinkValue(Uri link, string key) =>
        Assert.IsType<string>(Assert.Single(QueryHelpers.ParseQuery(link.Fragment.TrimStart('#'))[key]));

    private static string Proof(MimeMessage message, string recipient) => LinkValue(MailLink(message, recipient), "proof");

    private sealed record Completion(string Status, bool MatchesSession);

    private sealed class AccountClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
