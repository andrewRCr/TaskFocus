using System.Net;
using System.Net.Http.Json;
using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests
{
    public sealed class ProfileAndSettingsSyncTests : IDisposable
    {
        private readonly AccountApi _api = new();
        private readonly Client _client;

        public ProfileAndSettingsSyncTests() => _client = new Client(_api);

        [Fact]
        public async Task ChangingASettingSavesItAndTheTaskEditsQueuedWithIt()
        {
            await _client.Sync(); // signing in

            _client.ChangeSettings(x => { x.DeleteDelayDays = 60; x.CleanUpDelayDays = 3; x.CleanUpImmediately = true; });
            _client.RenameTask(1, "Renamed");
            await _client.Sync();

            Assert.Equal(["PUT settings", "PUT task 1"], _api.Writes);
            Assert.Equal((60, 3, true), (_api.Settings.DeleteDelayDays, _api.Settings.CleanUpDelayDays, _api.Settings.CleanUpImmediately));
            Assert.Equal("Renamed", _api.StoredTask.TaskName);
            Assert.Equal(ESyncStatus.Synchronized, _client.Data.GetCurrentSyncStatus());
            Assert.Equal(2, _client.Data.GetDataStateLastSyncResult().NumRowsUpdated); // the Settings page reports both

            await _client.Sync();
            Assert.Equal(2, _api.Writes.Count); // nothing is sent again
        }

        [Fact]
        public async Task ChangingTheNameSavesItAndTheTaskEditsQueuedWithIt()
        {
            await _client.Sync(); // signing in

            _client.ChangeName("New", "Name");
            _client.RenameTask(1, "Renamed");
            await _client.Sync();

            Assert.Equal(["PUT name", "PUT task 1"], _api.Writes);
            Assert.Equal(("New", "Name"), (_api.User.FirstName, _api.User.LastName));
            Assert.Equal("Renamed", _api.StoredTask.TaskName);
            Assert.Equal(ESyncStatus.Synchronized, _client.Data.GetCurrentSyncStatus());
        }

        [Fact]
        public async Task ASecondChangeInTheSameSessionIsSavedToo()
        {
            await _client.Sync(); // signing in

            _client.ChangeSettings(x => x.DeleteDelayDays = 60);
            _client.ChangeName("First", "Change");
            await _client.Sync();
            _client.ChangeSettings(x => x.DeleteDelayDays = 45);
            _client.ChangeName("Second", "Change");
            await _client.Sync();

            Assert.Equal(["PUT name", "PUT settings", "PUT name", "PUT settings"], _api.Writes);
            Assert.Equal(45, _api.Settings.DeleteDelayDays);
            Assert.Equal("Second", _api.User.FirstName);
        }

        [Fact]
        public async Task SigningInAgainLoadsTheSavedNameAndSettingsAndTheNextChangeIsSaved()
        {
            await _client.Sync(); // signing in
            _client.ChangeSettings(x => x.DeleteDelayDays = 60);
            _client.ChangeName("New", "Name");
            await _client.Sync();

            var later = new Client(_api);
            await later.Sync();

            Assert.Equal(60, later.Data.GetDataStateUserSettings()!.DeleteDelayDays);
            Assert.Equal(("New", "Name"), (later.Data.GetDataStateCurrentUser()!.FirstName, later.Data.GetDataStateCurrentUser()!.LastName));

            later.ChangeSettings(x => x.DeleteDelayDays = 30);
            later.ChangeName("Newer", "Name");
            await later.Sync();
            Assert.Equal((30, "Newer"), (_api.Settings.DeleteDelayDays, _api.User.FirstName));
        }

        [Fact]
        public async Task ChangesSavedOnAnotherDeviceAreShownHereAfterTheNextSyncAndKeptByLaterChanges()
        {
            var other = new Client(_api);
            await _client.Sync(); // signing in on both
            await other.Sync();

            other.ChangeSettings(x => x.DeleteDelayDays = 90);
            other.ChangeName("Elsewhere", "Name");
            await other.Sync();
            await _client.Sync();

            Assert.Equal(90, _client.Data.GetDataStateUserSettings()!.DeleteDelayDays);
            Assert.Equal("Elsewhere", _client.Data.GetDataStateCurrentUser()!.FirstName);

            _client.ChangeSettings(x => x.CleanUpDelayDays = 3);
            _client.ChangeName("Elsewhere", "Changed");
            await _client.Sync();

            Assert.Equal((90, 3), (_api.Settings.DeleteDelayDays, _api.Settings.CleanUpDelayDays));
            Assert.Equal(("Elsewhere", "Changed"), (_api.User.FirstName, _api.User.LastName));
        }

        // the server changes an address without touching the row's timestamps
        [Fact]
        public async Task AnAddressChangedElsewhereIsShownHereAfterTheNextSync()
        {
            await _client.Sync(); // signing in
            _api.User.Email = "changed@example.test";
            await _client.Sync();
            Assert.Equal("changed@example.test", _client.Data.GetDataStateCurrentUser()!.Email);
            Assert.Empty(_api.Writes);
        }

        // the later edit wins: another device saved its change after the one made here
        [Fact]
        public async Task AChangeSavedOnAnotherDeviceAfterOneMadeHereIsKeptAndShownHere()
        {
            await _client.Sync(); // signing in

            _client.ChangeSettings(x => x.DeleteDelayDays = 60);
            _client.ChangeName("Here", "Name");
            _client.RenameTask(1, "Renamed");
            _api.SaveElsewhere(deleteDelayDays: 90, firstName: "Elsewhere");
            await _client.Sync();

            Assert.Equal(["PUT task 1"], _api.Writes);
            Assert.Equal((90, "Elsewhere"), (_api.Settings.DeleteDelayDays, _api.User.FirstName));
            Assert.Equal(90, _client.Data.GetDataStateUserSettings()!.DeleteDelayDays);
            Assert.Equal("Elsewhere", _client.Data.GetDataStateCurrentUser()!.FirstName);
            Assert.Equal("Renamed", _api.StoredTask.TaskName);
            Assert.Equal(ESyncStatus.Synchronized, _client.Data.GetCurrentSyncStatus());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AChangeSavedAtSignOutIsKeptByTheNextChange(bool name)
        {
            await _client.Sync(); // signing in
            Change(name, 1);
            _api.FailNextSave = Failure.Unreachable;
            await _client.SyncFails();

            await _client.SignOutAndIn();
            await _client.Sync();

            Assert.Equal(1, Saved(name));
            Assert.Equal(1, Shown(name));

            ChangeSibling(name);
            await _client.Sync();
            Assert.Equal(1, Saved(name));
            Assert.True(name ? _api.User.LastName == "Sibling" : _api.Settings.CleanUpDelayDays == 3);
        }

        // the server saves the change but its reply is lost, and another change follows it
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AChangeMadeAfterASaveWhoseReplyIsLostIsSaved(bool name)
        {
            await _client.Sync(); // signing in
            Change(name, 1);
            _api.FailNextSave = Failure.ReplyLost;
            await _client.SyncFails();
            Assert.Equal(1, Saved(name));

            Change(name, 2);
            await _client.SignOutAndIn();
            await _client.Sync();

            Assert.Equal(2, Saved(name));
            Assert.Equal(2, Shown(name));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEditMadeRightAfterSignInKeepsTheChangeSavedAtSignOut(bool name)
        {
            await _client.Sync(); // signing in
            Change(name, 1);
            _api.FailNextSave = Failure.Unreachable;
            await _client.SyncFails();

            await _client.SignOutAndIn();
            Assert.Equal(1, Shown(name));
            ChangeSibling(name);
            await _client.Sync();

            Assert.Equal(1, Saved(name));
            Assert.True(name ? _api.User.LastName == "Sibling" : _api.Settings.CleanUpDelayDays == 3);
        }

        // another device saved a change after the one whose save failed here, so that one is shown, and kept
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AChangeReplacedOnAnotherDeviceWhileItWaitedIsDroppedOnSigningInAgain(bool name)
        {
            await _client.Sync(); // signing in
            Change(name, 1);
            _api.FailNextSave = Failure.Unreachable;
            await _client.SyncFails();
            _api.SaveElsewhere(deleteDelayDays: 90, firstName: "Elsewhere");

            await _client.SignOutAndIn();
            Assert.Equal((90, "Elsewhere"), (_client.Data.GetDataStateUserSettings()!.DeleteDelayDays, _client.Data.GetDataStateCurrentUser()!.FirstName));
            ChangeSibling(name);
            await _client.Sync();

            Assert.Equal((90, "Elsewhere"), (_api.Settings.DeleteDelayDays, _api.User.FirstName));
            Assert.True(name ? _api.User.LastName == "Sibling" : _api.Settings.CleanUpDelayDays == 3);
        }

        // the server's row carries timestamps ahead of this device's clock, from registration or a faster device
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEditIsSavedWhenTheRowsTimestampsAreAheadOfThisDevicesClock(bool pulled)
        {
            if (!pulled) _api.SaveElsewhere(deleteDelayDays: 90, firstName: "Elsewhere", minutesAhead: 5);
            await _client.Sync(); // signing in
            if (pulled)
            {
                _api.SaveElsewhere(deleteDelayDays: 90, firstName: "Elsewhere", minutesAhead: 5);
                await _client.Sync();
                Assert.Equal(90, _client.Data.GetDataStateUserSettings()!.DeleteDelayDays);
            }

            _client.ChangeSettings(x => x.DeleteDelayDays = 60);
            _client.ChangeName("Here", "Name");
            await _client.Sync();

            Assert.Equal((60, "Here"), (_api.Settings.DeleteDelayDays, _api.User.FirstName));
        }

        // the pages keep their bound copy when a save changes nothing they show, so typing in a field isn't reset
        [Fact]
        public async Task SavingKeepsTheCopiesThePagesAreBoundTo()
        {
            await _client.Sync(); // signing in
            var settings = _client.Data.GetDataStateUserSettings();
            var user = _client.Data.GetDataStateCurrentUser();

            _client.ChangeSettings(x => x.DeleteDelayDays = 60);
            _client.ChangeName("New", "Name");
            await _client.Sync();

            Assert.Equal((60, "New"), (_api.Settings.DeleteDelayDays, _api.User.FirstName));
            Assert.Same(settings, _client.Data.GetDataStateUserSettings());
            Assert.Same(user, _client.Data.GetDataStateCurrentUser());
        }

        [Theory]
        [InlineData(0, 7)]
        [InlineData(30, 0)]
        [InlineData(91, 7)]
        public async Task ADelayOutsideOneTo90DaysIsNotSentAndSyncKeepsRunning(int deleteDelayDays, int cleanUpDelayDays)
        {
            await _client.Sync(); // signing in

            _client.ChangeSettings(x => { x.DeleteDelayDays = deleteDelayDays; x.CleanUpDelayDays = cleanUpDelayDays; });
            _client.RenameTask(1, "Renamed");
            await _client.Sync();

            Assert.Equal(["PUT task 1"], _api.Writes);
            Assert.Equal((30, 7), (_api.Settings.DeleteDelayDays, _api.Settings.CleanUpDelayDays));
            Assert.Equal(ESyncStatus.Synchronized, _client.Data.GetCurrentSyncStatus());
        }

        // an emptied desktop delay field gives 0; the settings changed after it still save, with the delay as it was
        [Fact]
        public async Task AnEmptiedDelayFieldDoesNotStopOtherSettingsChangesFromSaving()
        {
            await _client.Sync(); // signing in

            _client.ChangeSettings(x => x.CleanUpDelayDays = 0);
            _client.ChangeSettings(x => x.CleanUpImmediately = true);
            await _client.Sync();

            Assert.Equal(["PUT settings"], _api.Writes);
            Assert.Equal((true, 7, 30), (_api.Settings.CleanUpImmediately, _api.Settings.CleanUpDelayDays, _api.Settings.DeleteDelayDays));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SignOutSavesChangesWhenTheRowsTimestampsAreAhead(bool name)
        {
            _api.SaveElsewhere(deleteDelayDays: 90, firstName: "Old", minutesAhead: 5);
            await _client.Sync(); // signing in
            Change(name, 1);
            _api.FailNextSave = Failure.Unreachable;
            await _client.SyncFails();

            await _client.SignOutAndIn();
            Assert.Equal(1, Shown(name));
            await _client.Sync();
            Assert.Equal(1, Saved(name));
        }

        public void Dispose() => _api.Dispose();

        private static readonly string[] Names = ["Old", "First", "Second"];
        private static readonly int[] Delays = [30, 60, 45];

        // the row loaded on signing in again is a different one from the row the waiting change was made to
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AWaitingChangeIsDroppedWhenTheRowLoadedOnSigningInIsADifferentOne(bool name)
        {
            await _client.Sync(); // signing in
            Change(name, 1);
            _api.FailNextSave = Failure.Unreachable;
            await _client.SyncFails();

            _api.ServeAnotherRow("another-row", Names[2], Delays[2]);
            await _client.SignOutAndIn(discard: true);
            Assert.Equal(2, Shown(name));
            await _client.Sync();

            Assert.Equal(2, Saved(name));
            Assert.DoesNotContain(name ? "PUT name" : "PUT settings", _api.Writes);
        }

        // a second change, made while the first is being saved, is saved by the next sync
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AChangeMadeWhileTheLastOneIsBeingSavedIsSavedByTheNextSync(bool name)
        {
            await _client.Sync(); // signing in

            Change(name, 1);
            _api.WhileSaving = () => Change(name, 2);
            await _client.Sync();
            Assert.Equal((1, 2), (Saved(name), Shown(name)));

            await _client.Sync();
            Assert.Equal((2, 2), (Saved(name), Shown(name)));
            await _client.SignOutAndIn();
            Assert.Equal(2, Shown(name));
        }

        private void Change(bool name, int n)
        {
            if (name) _client.ChangeName(Names[n], "Name");
            else _client.ChangeSettings(x => x.DeleteDelayDays = Delays[n]);
        }

        private void ChangeSibling(bool name)
        {
            if (name) _client.ChangeName(_client.Data.GetDataStateCurrentUser()!.FirstName!, "Sibling");
            else _client.ChangeSettings(x => x.CleanUpDelayDays = 3);
        }

        private int Saved(bool name) => name ? Array.IndexOf(Names, _api.User.FirstName) : Array.IndexOf(Delays, _api.Settings.DeleteDelayDays);

        private int Shown(bool name) => name
            ? Array.IndexOf(Names, _client.Data.GetDataStateCurrentUser()!.FirstName)
            : Array.IndexOf(Delays, _client.Data.GetDataStateUserSettings()!.DeleteDelayDays);

        private enum Failure { None, Unreachable, ReplyLost }

        private sealed class Client
        {
            private readonly DataSyncService _sync;

            public Client(AccountApi api)
            {
                IMapper mapper = new MapperConfiguration(cfg =>
                {
                    cfg.CreateMap<UserModel, UserDisplayModel>().ReverseMap();
                    cfg.CreateMap<UserSettingsModel, UserSettingsDisplayModel>().ReverseMap();
                    cfg.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
                    cfg.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
                    cfg.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
                }).CreateMapper();

                var state = new DataState();
                var helper = new DataHelper(mapper, state);
                var users = new UserEndpoint(api);
                var tasks = new TaskEndpoint(api);
                var projects = new ProjectEndpoint(api);
                var contexts = new ContextEndpoint(api);
                Data = new DataService(mapper, helper, state, users, tasks, projects, contexts, NullLogger<DataService>.Instance);
                _sync = new DataSyncService(mapper, helper, state, users, tasks, projects, contexts, NullLogger<DataSyncService>.Instance, Data);
            }

            public DataService Data { get; }

            public async Task Sync() => Assert.True(await _sync.TrySync(onFailure: e => Assert.Fail(e.ToString())));

            public async Task SyncFails() => Assert.False(await _sync.TrySync());

            public async Task SignOutAndIn(bool discard = false)
            {
                if (!discard) Assert.True(await _sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
                Data.ResetDataStateOnLogout();
                await Sync();
            }

            // as the settings page does: it edits the working copy, and each change saves it
            public void ChangeSettings(Action<UserSettingsDisplayModel> change)
            {
                var settings = Data.GetDataStateUserSettings()!;
                change(settings);
                Data.UpdateSettingsData(settings);
            }

            public void ChangeName(string firstName, string lastName)
            {
                var user = Data.GetDataStateCurrentUser()!;
                (user.FirstName, user.LastName) = (firstName, lastName);
                Data.UpdateUserNameData(user);
            }

            public void RenameTask(int id, string name)
            {
                var task = Data.GetDataStateTasks()!.Single(x => x.Id == id);
                task.TaskName = name;
                Data.UpdateTaskData(task);
            }
        }

        // stores what the API stores: the edited fields and both timestamps from the request
        private sealed class AccountApi : HttpMessageHandler, IAPIHelper
        {
            private const string UserId = "test-user";
            private static readonly DateTimeOffset Registered = DateTimeOffset.Now.AddDays(-10);

            public AccountApi() => APIClient = new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://taskfocus.test") };

            public HttpClient APIClient { get; }
            public List<string> Writes { get; } = [];
            public Failure FailNextSave { get; set; }
            public Action? WhileSaving { get; set; } // runs once a save is stored, before its reply arrives
            public UserModel User { get; } = new() { Id = UserId, Email = "user@example.invalid", FirstName = "Old", LastName = "Name", ServerLastUpdated = Registered, ClientLastUpdated = Registered };
            public UserSettingsModel Settings { get; } = new() { Id = UserId.PadRight(128), ServerLastUpdated = Registered, ClientLastUpdated = Registered }; // a fixed-width column
            public TaskModel StoredTask { get; private set; } = new() { Id = 1, UserId = UserId, TaskName = "Task", InboxIndex = 0, ServerLastUpdated = Registered, ClientLastUpdated = Registered };

            // another device saves a change a moment after this one's (stamped by its clock, which may be ahead).
            // from now on, the server returns a different row, with its own values.
            public void ServeAnotherRow(string id, string firstName, int deleteDelayDays)
            {
                (User.Id, User.FirstName, Settings.Id, Settings.DeleteDelayDays) = (id, firstName, id.PadRight(128), deleteDelayDays);
            }

            public void SaveElsewhere(int deleteDelayDays, string firstName, int minutesAhead = 0)
            {
                var at = DateTimeOffset.Now.AddSeconds(1).AddMinutes(minutesAhead);
                (Settings.DeleteDelayDays, Settings.ClientLastUpdated, Settings.ServerLastUpdated) = (deleteDelayDays, at, at);
                (User.FirstName, User.ClientLastUpdated, User.ServerLastUpdated) = (firstName, at, at);
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
                switch (request.Method.Method, path)
                {
                    case ("GET", "/api/user/getcurrentuser"):
                        return JsonResponse(User);

                    case ("GET", "/api/user/getcurrentusersettings"):
                        return JsonResponse(Settings);

                    case ("GET", "/api/task/getalltasksforuser"):
                        return JsonResponse(new[] { StoredTask });

                    case ("GET", "/api/project/getallprojectsforuser"):
                        return JsonResponse(Array.Empty<ProjectModel>());

                    case ("GET", "/api/context/getallcontextsforuser"):
                        return JsonResponse(Array.Empty<ContextModel>());

                    case ("GET", "/api/task/gettaskbyid/1"):
                        return JsonResponse(StoredTask);

                    case ("PUT", "/api/user/updatename"):
                        var name = (await request.Content!.ReadFromJsonAsync<UserModel>(cancellationToken))!;
                        return Save(() =>
                        {
                            (User.FirstName, User.LastName) = (name.FirstName, name.LastName);
                            (User.ServerLastUpdated, User.ClientLastUpdated) = (name.ServerLastUpdated, name.ClientLastUpdated);
                            Writes.Add("PUT name");
                        });

                    case ("PUT", "/api/user/put/settings"):
                        var settings = (await request.Content!.ReadFromJsonAsync<UserSettingsModel>(cancellationToken))!;
                        if (settings.CleanUpDelayDays is < 1 or > 90 || settings.DeleteDelayDays is < 1 or > 90)
                        {
                            return new HttpResponseMessage(HttpStatusCode.BadRequest);
                        }
                        return Save(() =>
                        {
                            (Settings.CleanUpImmediately, Settings.CleanUpDelayDays, Settings.DeleteDelayDays) =
                                (settings.CleanUpImmediately, settings.CleanUpDelayDays, settings.DeleteDelayDays);
                            (Settings.ServerLastUpdated, Settings.ClientLastUpdated) = (settings.ServerLastUpdated, settings.ClientLastUpdated);
                            Writes.Add("PUT settings");
                        });

                    case ("PUT", "/api/task/put"):
                        StoredTask = (await request.Content!.ReadFromJsonAsync<TaskModel>(cancellationToken))!;
                        Writes.Add($"PUT task {StoredTask.Id}");
                        return new HttpResponseMessage(HttpStatusCode.OK);

                    default:
                        throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
                }
            }

            private HttpResponseMessage Save(Action store)
            {
                var failure = FailNextSave;
                FailNextSave = Failure.None;
                if (failure == Failure.Unreachable) throw new HttpRequestException("unreachable");
                store();
                var whileSaving = WhileSaving;
                WhileSaving = null;
                whileSaving?.Invoke();
                if (failure == Failure.ReplyLost) throw new HttpRequestException("reply lost");
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            private static HttpResponseMessage JsonResponse<T>(T value) =>
                new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

            protected override void Dispose(bool disposing)
            {
                if (disposing) APIClient.Dispose();
                base.Dispose(disposing);
            }

            public string GetLoggedInUserId() => UserId;
            public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
            public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
            public void LogOutUser() => throw new NotSupportedException();
        }
    }
}
