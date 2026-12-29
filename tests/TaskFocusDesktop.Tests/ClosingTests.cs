using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.Configuration;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusDesktop.Views;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;
using TypedFixture = TaskFocusDesktop.Tests.TypedTextTests.Fixture;

namespace TaskFocusDesktop.Tests;

public sealed class ClosingTests
{
    [Fact]
    public Task RepeatedClosesWaitForOneSave() => WpfThread.Run(async () =>
    {
        await using var f = await ClosingWindow.Open();
        f.Edit();
        using var reply = f.Session.Api.Hold("task", "put");

        f.Window.Close();
        await WaitFor(reply.Arrived, "the task save");
        Assert.True(f.Window.IsVisible);
        Assert.Equal("Saving your changes...", f.Status.Text);
        for (int i = 0; i < 2; i++)
        {
            f.Window.Close();
            Assert.True(f.Window.IsVisible);
            Assert.Equal(1, f.Wire.TaskSaveAttempts);
        }

        reply.Release();
        await f.WaitForClose();
        Assert.Equal("Edited before closing", Assert.Single(f.Session.Api.TaskPuts));
        Assert.Equal(1, f.Wire.TaskSaveAttempts);
    });

    [Fact]
    public Task StayingOpenAfterAFailedSaveLetsTheNextCloseAskAgain() => WpfThread.Run(async () =>
    {
        await using var f = await ClosingWindow.Open();
        f.Edit();
        f.Wire.RejectTaskSaves = true;

        await f.WaitForChoice(f.Window.Close);
        await f.Stay("Stay open");
        Assert.True(f.Window.IsVisible);
        Assert.Equal(("first", "password"), f.Credentials.Saved);
        Assert.Equal(0, f.Credentials.Forgets);
        f.Session.RenameTask("Edited again");

        await f.WaitForChoice(f.Window.Close);
        int attempted = f.Wire.TaskSaveAttempts;
        Assert.Equal(2, attempted);
        Assert.Equal(["Edited before closing", "Edited again"], f.Wire.RejectedTaskNames);
        f.Choose("Close anyway");
        await f.WaitForClose();
        Assert.Equal(attempted, f.Wire.TaskSaveAttempts);
        Assert.Empty(f.Session.Api.Writes);
    });

    [Fact]
    public Task LoggingOutThenClosingSharesTheSaveAndForgetsTheSignInAfterward() => WpfThread.Run(async () =>
    {
        await using var f = await ClosingWindow.Open();
        f.Edit();
        using var reply = f.Session.Api.Hold("task", "put");

        var logout = f.LogOut();
        await WaitFor(reply.Arrived, "the task save");
        f.Window.Close();
        Assert.True(f.Window.IsVisible);
        Assert.Equal(("first", "password"), f.Credentials.Saved);
        Assert.Equal(0, f.Credentials.Forgets);

        reply.Release();
        await WaitFor(logout, "the log out request to finish");
        await f.WaitForClose();
        Assert.Null(f.Credentials.Saved);
        Assert.Equal(1, f.Credentials.Forgets);
        Assert.Equal("Edited before closing", Assert.Single(f.Session.Api.TaskPuts));
        Assert.Equal(1, f.Wire.TaskSaveAttempts);
    });

    [Fact]
    public Task StayingSignedInAfterALogoutSaveFailsKeepsTheSignIn() => WpfThread.Run(async () =>
    {
        await using var f = await ClosingWindow.Open();
        f.Edit();
        f.Wire.RejectTaskSaves = true;
        using var reply = f.Wire.HoldRejectedSave = new("task", "put");

        var logout = f.LogOut();
        await WaitFor(reply.Arrived, "the task save");
        f.Window.Close();
        Assert.True(f.Window.IsVisible);
        await f.WaitForChoice(reply.Release);
        await f.Stay("Stay signed in");
        await WaitFor(logout, "the log out request to finish");

        Assert.True(f.Window.IsVisible);
        Assert.Equal(("first", "password"), f.Credentials.Saved);
        Assert.Equal(0, f.Credentials.Forgets);
        Assert.Equal(1, f.Wire.TaskSaveAttempts);
    });

    [Fact]
    public Task ClosingNormallyAllowsTheNextWindowToSignInAutomatically() => WpfThread.Run(async () =>
    {
        var credentials = new SavedCredentials();
        credentials.Save("first", "password");
        await using (var f = await ClosingWindow.Open(credentials))
        {
            f.Window.Close();
            await f.WaitForClose();
        }

        Assert.Equal(("first", "password"), credentials.Saved);
        Assert.Equal(0, credentials.Forgets);
        await using var next = await ClosingWindow.Open(credentials, signedIn: false, autoLogin: true);
        await next.WaitForSignIn();
        Assert.Equal(1, credentials.Reads);
        Assert.Equal(1, next.Wire.SignIns);
    });

    [Fact]
    public Task ClosingWhileSignedOutDoesNotWaitForASave() => WpfThread.Run(async () =>
    {
        await using var f = await ClosingWindow.Open(signedIn: false);
        Assert.False(f.Model.IsUserLoggedIn);
        Assert.Equal(0, f.Wire.Requests);
        f.Window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(f.Window.IsVisible, "A signed-out window should close on the next dispatcher turn.");
        await f.WaitForClose();
        Assert.Equal(0, f.Wire.Requests);
        Assert.Equal(0, f.Credentials.Forgets);
    });

    [Fact]
    public Task ClosingDismissesNewTaskAndIgnoresItsLateSubmit() => WpfThread.Run(async () =>
    {
        await using var f = await ClosingWindow.Open();
        var dialog = f.Model.ShowDialog(ViewCatalog.DialogView.AddNewTaskDialog);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(f.Dialogs.IsOpen);
        var view = Assert.IsAssignableFrom<FrameworkElement>(f.Dialogs.DialogContent);
        var draft = Assert.IsType<NewTaskDialogViewModel>(view.DataContext);
        draft.NewTask!.TaskName = "Late task";
        f.Edit();
        using var reply = f.Session.Api.Hold("task", "put");

        f.Window.Close();
        await WaitFor(reply.Arrived, "the task save");
        await WaitFor(dialog, "the New Task dialog to close");
        Assert.False(f.Dialogs.IsOpen);
        draft.ProcessSubmitActionCommand.Execute(null);
        reply.Release();
        await f.WaitForClose();
        Assert.Equal("Edited before closing", Assert.Single(f.Session.Api.TaskPuts));
        Assert.DoesNotContain(f.Session.Api.Accounts["first"].Tasks, task => task.TaskName == "Late task");
        Assert.Single(f.Session.Api.Writes);
    });

    private static async Task WaitFor(Task task, string description)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"Timed out waiting for {description}.");
        }
    }

    private sealed class ClosingWindow : IAsyncDisposable
    {
        private readonly EventAggregator _events = new();
        private readonly LoggedInUserModel _user = new();
        private readonly AppState _app = new() { AppWindowHeight = 800 };
        private readonly Func<Type, string, object> _getInstance = IoC.GetInstance;
        private readonly Func<Type, IEnumerable<object>> _getAllInstances = IoC.GetAllInstances;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _signedIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object? _sharedIdentifier = WpfThread.ShellHost.Identifier;
        private readonly APIHelper _api;
        private int _closedCount;

        internal SavedCredentials Credentials { get; }
        internal SessionFixture Session { get; }
        internal ClosingTransport Wire { get; private set; } = null!;
        internal ShellViewModel Model { get; private set; } = null!;
        internal ShellView Window { get; private set; } = null!;
        internal DialogHost Dialogs { get; private set; } = null!;
        internal TextBlock Status => TypedFixture.Descendants<TextBlock>(Window)
            .Single(text => BindingOperations.GetBinding(text, TextBlock.TextProperty)?.Path?.Path == nameof(ShellViewModel.SyncStatusStr));

        private ClosingWindow(SavedCredentials credentials)
        {
            Credentials = credentials;
            APIHelper? api = null;
            Session = new(connect: server =>
            {
                Wire = new ClosingTransport(server);
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["api"] = "https://taskfocus.test" }).Build();
                return api = APIHelper.WithTransport(_user, configuration, Wire);
            });
            _api = api!;
        }

        internal static async Task<ClosingWindow> Open(SavedCredentials? credentials = null,
            bool signedIn = true, bool autoLogin = false)
        {
            if (credentials == null)
            {
                credentials = new SavedCredentials();
                if (signedIn) credentials.Save("first", "password");
            }

            var f = new ClosingWindow(credentials);
            try
            {
                f._app.IsAuthenticated = signedIn;
                f._app.ShouldAutoLogin = autoLogin;
                if (signedIn)
                {
                    await f._api.GetLoggedInUserInfoAsync("first");
                    Assert.True(await f.Session.Sync.TrySync());
                }

                await f.Show();
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        private async Task Show()
        {
            LoadResources();
            WpfThread.ShellHost.Identifier = null;
            IoC.GetInstance = (type, _) => type.Name switch
            {
                nameof(AuthWidgetViewModel) => new AuthWidgetViewModel(_user, _events, _app, Session.Data, Session.State),
                nameof(NavMenuViewModel) => new NavMenuViewModel(_events, _app),
                nameof(InboxViewModel) => new InboxViewModel(_events, _app, null!, Session.State, Session.Data, Session.Helper),
                nameof(LoginWidgetViewModel) => new LoginWidgetViewModel(_api, null!, _events, _app, Session.Data, Credentials),
                nameof(HomeViewModel) => new HomeViewModel(_events, _app, new UserEndpoint(_api)),
                _ => throw new InvalidOperationException(type.Name)
            };
            IoC.GetAllInstances = _ => [];
            if (!AssemblySource.Instance.Contains(typeof(ShellView).Assembly))
                AssemblySource.Instance.Add(typeof(ShellView).Assembly);

            Model = new ShellViewModel(_api, _user, _events, Session.Data, Session.Sync, Session.Helper, Session.State, _app, Credentials);
            Model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(Model.IsUserLoggedIn) && Model.IsUserLoggedIn) _signedIn.TrySetResult();
            };
            Window = new ShellView
            {
                WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false,
                ShowInTaskbar = false, Left = -20000, Top = -20000
            };
            Window.Closed += (_, _) =>
            {
                _closedCount++;
                _closed.TrySetResult();
            };
            ViewModelBinder.Bind(Model, Window, null);
            Window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Dialogs = TypedFixture.Descendants<DialogHost>(Window).Single();
        }

        internal void Edit() => Session.RenameTask("Edited before closing");

        internal Task LogOut() =>
            Model.HandleAsync(new AuthStatusChangedEvent(false, Session.Data.SessionToken), default);

        internal async Task WaitForChoice(System.Action start)
        {
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOpened(object sender, DialogOpenedEventArgs args) => opened.TrySetResult();
            Dialogs.DialogOpened += OnOpened;
            try
            {
                start();
                var first = Task.WhenAny(opened.Task, _closed.Task);
                await WaitFor(first, "the save choice to open");
                Assert.Same(opened.Task, await first);
                Assert.True(Dialogs.IsOpen);
            }
            finally { Dialogs.DialogOpened -= OnOpened; }
        }

        internal async Task Stay(string label)
        {
            var editable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(Model.CanEditContent) && Model.CanEditContent) editable.TrySetResult();
            }
            Model.PropertyChanged += OnChanged;
            try
            {
                Choose(label);
                var first = Task.WhenAny(editable.Task, _closed.Task);
                await WaitFor(first, "the window to allow edits again");
                Assert.Same(editable.Task, await first);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(Dialogs.IsOpen);
            }
            finally { Model.PropertyChanged -= OnChanged; }
        }

        internal void Choose(string label)
        {
            var content = Assert.IsType<StackPanel>(Dialogs.DialogContent);
            var buttons = Assert.IsType<StackPanel>(content.Children[1]);
            var button = buttons.Children.OfType<Button>().Single(item => Equals(item.Content, label));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        internal async Task WaitForClose()
        {
            await WaitFor(_closed.Task, "the window to close");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(Window.IsVisible);
            Assert.Equal(1, _closedCount);
        }

        internal Task WaitForSignIn() => WaitFor(_signedIn.Task, "automatic sign-in");

        public async ValueTask DisposeAsync()
        {
            try
            {
                Dialogs?.CurrentSession?.Close();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (Window is not null && !_closed.Task.IsCompleted)
                {
                    // bypass the close decision in cleanup, even when that decision caused the test to fail
                    typeof(ShellView).GetField("_closeApproved", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(Window, true);
                    Window.Close();
                }
                Session.Data.ResetDataStateOnLogout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            finally
            {
                WpfThread.ShellHost.Identifier = _sharedIdentifier;
                IoC.GetInstance = _getInstance;
                IoC.GetAllInstances = _getAllInstances;
                _api.APIClient.Dispose();
                Session.Dispose();
            }
        }

        private static void LoadResources()
        {
            TaskEditorCommitTests.LoadResources();
            var resources = Application.Current.Resources;
            if (!resources.Contains("BaseMainContentViewStyle"))
                Add("Styles/ContentViews");
            if (!resources.Contains("NavMenuItem_Template"))
            {
                resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
                resources["InvertableBooleanToVisibilityConverter"] = new InvertableBooleanToVisibilityConverter();
                Add("Styles/Windows");
                Add("Templates/MiniNavMenuTemplate");
                Add("Templates/NavMenuItemTemplate");
            }

            void Add(string path) => resources.MergedDictionaries.Add(
                new() { Source = new Uri($"pack://application:,,,/TaskFocusDesktop;component/{path}.xaml") });
        }
    }

    private sealed class SavedCredentials : ISavedSignIn
    {
        internal (string Username, string Password)? Saved { get; private set; }
        internal int Reads { get; private set; }
        internal int Forgets { get; private set; }

        public (string Username, string Password)? Read()
        {
            Reads++;
            return Saved;
        }

        public void Save(string username, string password) => Saved = (username, password);

        public void Forget()
        {
            Forgets++;
            Saved = null;
        }
    }

    private sealed class ClosingTransport(SessionApi api) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _server = new(api, disposeHandler: false);
        internal int Requests { get; private set; }
        internal int SignIns { get; private set; }
        internal int TaskSaveAttempts { get; private set; }
        internal List<string> RejectedTaskNames { get; } = [];
        internal bool RejectTaskSaves { get; set; }
        internal SessionApi.HeldReply? HoldRejectedSave { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/token")
            {
                SignIns++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new AuthenticatedUser { AccessToken = "first" }) };
            }
            if (path.EndsWith("/CheckUserExists", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/CheckUserEmailConfirmed", StringComparison.OrdinalIgnoreCase))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(true) };

            if (request.Method == HttpMethod.Put && path.Equals("/api/task/put", StringComparison.OrdinalIgnoreCase))
            {
                TaskSaveAttempts++;
                if (RejectTaskSaves)
                {
                    var sent = (await request.Content!.ReadFromJsonAsync<TaskModel>(cancellationToken))!;
                    RejectedTaskNames.Add(sent.TaskName);
                    if (HoldRejectedSave is { } reply) await reply.WaitForRelease();
                    return new(HttpStatusCode.BadRequest);
                }
            }

            return await _server.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _server.Dispose();
            base.Dispose(disposing);
        }
    }
}
