using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using static TaskFocusAPI.IntegrationTests.RealClient;

namespace TaskFocusAPI.IntegrationTests;

// as TwoDeviceTests, for the name and settings: this device saves right away, as the web does
[Collection(ApiCollection.Name)]
public sealed class SettingsOnTwoDevicesTests(ApiFixture fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeReplacedOnAnotherDeviceStaysReplaced(bool name)
    {
        var user = await fixture.CreateUserAsync();
        using var server = await fixture.CreateAuthenticatedClientAsync(user);
        using var line = new Line(fixture.Factory.Server.CreateHandler());
        using var slow = new HttpClient(line) { BaseAddress = server.BaseAddress };
        slow.DefaultRequestHeaders.Authorization = server.DefaultRequestHeaders.Authorization;
        var here = MakeClient(new Session(slow, user.Id), saveImmediately: true);
        var there = MakeClient(new Session(server, user.Id));
        try
        {
            Assert.True(await here.Sync.TrySync());
            Assert.True(await there.Sync.TrySync());

            // a change made here is on its way when a later one is saved on the other device
            line.Hold();
            Change(here.Data, name, "Older", 5);
            await line.Waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Change(there.Data, name, "Newer", 90);
            Assert.True(await there.Sync.TrySync());
            line.Release();
            await Saved(here.Sync);

            Assert.Equal(name ? "Newer" : "90", name ? here.Data.GetDataStateCurrentUser()!.FirstName : $"{here.Data.GetDataStateUserSettings()!.DeleteDelayDays}");

            // the next change sends the whole row
            if (name)
            {
                var shown = here.Data.GetDataStateCurrentUser()!;
                shown.LastName = "Second";
                here.Data.UpdateUserNameData(shown);
            }
            else
            {
                var shown = here.Data.GetDataStateUserSettings()!;
                shown.CleanUpDelayDays = 3;
                here.Data.UpdateSettingsData(shown);
            }
            await Saved(here.Sync);

            var users = new UserEndpoint(new Session(server, user.Id));
            if (name)
            {
                var stored = await users.GetCurrentUserData();
                Assert.Equal(("Newer", "Second"), (stored.FirstName, stored.LastName));
            }
            else
            {
                var stored = await users.GetCurrentUserSettings();
                Assert.Equal((90, 3), (stored.DeleteDelayDays, stored.CleanUpDelayDays));
            }
        }
        finally
        {
            line.Release();
            here.Data.ResetDataStateOnLogout();
            there.Data.ResetDataStateOnLogout();
        }
    }

    private static void Change(DataService data, bool name, string firstName, int deleteDelayDays)
    {
        if (name)
        {
            var user = data.GetDataStateCurrentUser()!;
            user.FirstName = firstName;
            data.UpdateUserNameData(user);
        }
        else
        {
            var settings = data.GetDataStateUserSettings()!;
            settings.DeleteDelayDays = deleteDelayDays;
            data.UpdateSettingsData(settings);
        }
    }

    private static async Task Saved(DataSyncService sync)
    {
        for (int i = 0; i < 200 && (sync.SaveSnapshot.Pending || sync.SaveSchedule.Saving); i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(sync.SaveSnapshot.Pending);
        Assert.False(sync.SaveSchedule.Saving);
    }

    // holds this device's requests back until released
    private sealed class Line(HttpMessageHandler target) : DelegatingHandler(target)
    {
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _held;

        internal Task Waiting => _waiting.Task;
        internal void Hold() => _held = true;
        internal void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_held)
            {
                _waiting.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
