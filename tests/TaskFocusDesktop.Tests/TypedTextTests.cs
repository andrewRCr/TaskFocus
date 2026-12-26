using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Caliburn.Micro;
using TaskFocusDesktop.CustomControls;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusDesktop.Views;
using TaskFocusDesktop.Views.Components;
using TaskFocusDesktop.Views.MainContent;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;
using MainContentView = TaskFocusDesktop.Utilities.ViewCatalog.MainContentView;

namespace TaskFocusDesktop.Tests;

public sealed class TypedTextTests
{
    public enum Change { None, NewTaskHere, NewTaskElsewhere, SameTaskElsewhere, OrderElsewhere, OtherTaskDeletedElsewhere }

    public static TheoryData<string, Change> EditorsAndChanges()
    {
        var data = new TheoryData<string, Change>();
        foreach (var editor in new[] { "name", "date", "project" })
            foreach (var change in Enum.GetValues<Change>())
                data.Add(editor, change);
        return data;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ASyncKeepsANameBeingTypedInSettings(bool lastNameChangedElsewhere) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Settings);
        await f.Type(f.FirstName, "Half typ");
        f.FirstName.Select(4, 0);
        if (lastNameChangedElsewhere) f.ChangeUserElsewhere(user => user.LastName = "Elsewhere");

        for (int i = 0; i < 2; i++)
        {
            await f.Sync();
            Assert.Equal(("Half typ", 4), (f.FirstName.Text, f.FirstName.SelectionStart));
            Assert.Same(f.FirstName, Keyboard.FocusedElement);
        }

        if (lastNameChangedElsewhere) Assert.Equal("Elsewhere", f.LastName.Text);
        Keyboard.Focus(f.LastName);
        await f.Sync();
        Assert.Equal(("Half typ", lastNameChangedElsewhere ? "Elsewhere" : null), (f.Edits.Account.User.FirstName, f.Edits.Account.User.LastName));
    });

    [Fact]
    public Task ANameChangedElsewhereShowsInABoxNobodyTypedIn() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Settings);
        Keyboard.Focus(f.FirstName);
        f.ChangeUserElsewhere(user => user.FirstName = "Elsewhere");
        await f.Sync();
        Assert.Equal("Elsewhere", f.FirstName.Text);

        Keyboard.Focus(f.LastName);
        await f.Sync();
        Assert.Equal("Elsewhere", f.Edits.Account.User.FirstName);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task AnotherPageInTheMenuSavesANameTypedInSettings(bool syncedBefore, bool menuHasTheKeyboard) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Settings);
        if (syncedBefore) await f.Sync();
        await f.Type(f.FirstName, "New name");
        await f.PressToday(menuHasTheKeyboard);
        await f.Sync();
        Assert.Equal("New name", f.Edits.Account.User.FirstName);
    });

    [Fact]
    public Task AnotherPageInTheMenuSavesADateTypedInATask() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox);
        var due = DateTime.Today.AddDays(9);
        await f.Type(f.DueDate(1), due.ToShortDateString());
        await f.PressToday(menuHasTheKeyboard: true);
        await f.Sync();
        Assert.Equal(due, f.Stored(1)!.DueDate);
    });

    [Fact]
    public Task AnotherPageLeavesTheKeyboardInTheMenu() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox);
        var box = f.TaskName(1);
        await f.Type(box, "New name");
        var entry = f.GiveMenuTheKeyboard();
        Assert.Same(box, TypedText.BoxInUse(f.Window));

        await f.Shell.SwitchMainContentView(MainContentView.Today);
        Assert.Same(entry, Keyboard.FocusedElement);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingSavesATypedDate(bool menuHasTheKeyboard) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox);
        var due = DateTime.Today.AddDays(9);
        await f.Type(f.DueDate(1), due.ToShortDateString());
        if (menuHasTheKeyboard) f.GiveMenuTheKeyboard();
        Assert.True(await f.Shell.RequestCloseAsync());
        Assert.Equal(due, f.Stored(1)!.DueDate);
    });

    [Theory]
    [InlineData("no date", true)]
    [InlineData("", false)]
    public Task ClosingWithoutAProperDateStillCloses(string typed, bool keepsDate) => WpfThread.Run(async () =>
    {
        var due = DateTime.Today.AddDays(3);
        using var f = await Fixture.Open(MainContentView.Inbox, account => account.Tasks[0].DueDate = due);
        await f.Type(f.DueDate(1), typed);
        Assert.True(await f.Shell.RequestCloseAsync());
        Assert.Equal(keepsDate ? due : null, f.Stored(1)!.DueDate);
    });

    [Theory]
    [MemberData(nameof(EditorsAndChanges))]
    public Task ASyncKeepsTextBeingTypedInATask(string editor, Change change) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox, account =>
            account.Tasks.Add(new() { Id = 3, UserId = "first", TaskName = "first task 3", InboxIndex = 2 }));
        TextBox Box() => f.Editor(editor, 2);
        var box = Box();
        var typed = editor switch { "name" => "Half typ", "date" => DateTime.Today.AddDays(9).ToShortDateString(), _ => "first project" };
        await f.Type(box, typed);
        box.Select(4, 0);
        string[] expected = f.Apply(change);

        for (int i = 0; i < 2; i++)
        {
            await f.Sync();
            Assert.Equal(expected, f.Tasks.Select(task => task.TaskName));
            Assert.Same(box, Box());
            Assert.Same(box, Keyboard.FocusedElement);
            Assert.Equal((typed, 4), (box.Text, box.SelectionStart));
        }

        if (change == Change.SameTaskElsewhere) Assert.True(f.Row(2).Starred);
        await f.Leave(box);
        await f.Sync();
        var stored = f.Stored(2)!;
        Assert.Equal(change == Change.SameTaskElsewhere, stored.Starred);
        Assert.Equal(typed, editor switch { "name" => stored.TaskName, "date" => stored.DueDate?.ToShortDateString(), _ => stored.ProjectName });
    });

    [Fact]
    public Task ANewTaskKeepsANameTypedBeforeItsFirstSave() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox);
        f.Edits.Data.AddTask(new() { TaskName = "New task" });
        await f.Settle();
        var box = f.TaskName(null);
        await f.Type(box, "Renamed");
        await f.Sync();
        int id = f.Edits.Account.Tasks.Single(task => task.TaskName == "New task").Id!.Value;
        Assert.Same(box, f.TaskName(id));
        Assert.Equal("Renamed", box.Text);
        await f.Leave(box);
        await f.Sync();
        Assert.Equal("Renamed", f.Stored(id)!.TaskName);
    });

    [Theory]
    [InlineData("name", true)]
    [InlineData("date", true)]
    [InlineData("date", false)]
    [InlineData("project", true)]
    [InlineData("project", false)]
    public Task AChangeElsewhereShowsInABoxNobodyTypedIn(string editor, bool filled) => WpfThread.Run(async () =>
    {
        DateTime old = DateTime.Today.AddDays(3), changed = DateTime.Today.AddDays(4);
        using var f = await Fixture.Open(MainContentView.Inbox, account =>
        {
            account.Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "second project", OrderIndex = 1 });
            if (!filled) return;
            account.Tasks[0].DueDate = old;
            (account.Tasks[0].ProjectId, account.Tasks[0].ProjectName) = (1, "first project");
        });
        var box = f.Editor(editor, 1);
        Keyboard.Focus(box);
        await f.Settle();
        f.ChangeElsewhere(1, task =>
        {
            if (editor == "name") task.TaskName = "Elsewhere";
            else if (editor == "date") task.DueDate = changed;
            else (task.ProjectId, task.ProjectName) = (2, "second project");
        });
        await f.Sync();
        Assert.Equal(editor switch { "name" => "Elsewhere", "date" => changed.ToShortDateString(), _ => "second project" }, f.Editor(editor, 1).Text);

        await f.Leave(box);
        await f.Sync();
        var stored = f.Stored(1)!;
        if (editor == "name") Assert.Equal("Elsewhere", stored.TaskName);
        else if (editor == "date") Assert.Equal(changed, stored.DueDate);
        else Assert.Equal(2, stored.ProjectId);
        Assert.Empty(f.Edits.Api.TaskPuts);
    });

    // typed is March 4, which is the saved April 3 with day and month swapped
    [Theory]
    [InlineData("en-US", "3/4/2037", "3/23/2037")]
    [InlineData("en-GB", "04/03/2037", "23/03/2037")]
    [InlineData("fr-FR", "04/03/2037", "23/03/2037")]
    [InlineData("de-DE", "04.03.2037", "23.03.2037")]
    [InlineData("th-TH", "4/3/2037", "23/3/2037")]
    public Task ADateIsReadInTheFormatOfTheComputer(string format, string typed, string changedElsewhere) => WpfThread.Run(async () =>
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(format);
        try
        {
            foreach (bool typedIn in new[] { false, true })
            {
                using var f = await Fixture.Open(MainContentView.Inbox, account => account.Tasks[0].DueDate = new(2037, 4, 3));
                var box = f.DueDate(1);
                if (typedIn) await f.Type(box, typed);
                else Keyboard.Focus(box);
                f.ChangeElsewhere(1, task => task.DueDate = new(2037, 3, 23));
                await f.Sync();
                Assert.Equal(typedIn ? typed : changedElsewhere, f.DueDate(1).Text);

                await f.Leave(box);
                await f.Sync();
                Assert.Equal(new DateTime(2037, 3, typedIn ? 4 : 23), f.Stored(1)!.DueDate);
            }
        }
        finally { CultureInfo.CurrentCulture = previous; }
    });

    // the 4 of 45 days, saved, would delete tasks
    [Theory]
    [InlineData("days", "4", "45")]
    [InlineData("first name", "Half", "Half typed")]
    [InlineData("name", "Half", "Half typed")]
    [InlineData("date", "12/", "12/25/2037")]
    [InlineData("project", "first proj", "first project")]
    public Task SigningInAgainWaitsForWhatIsBeingTyped(string editor, string half, string whole) => WpfThread.Run(async () =>
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            using var f = await Fixture.Open(editor is "days" or "first name" ? MainContentView.Settings : MainContentView.Inbox);
            var box = editor switch { "days" => f.DeleteDays, "first name" => f.FirstName, _ => f.Editor(editor, 1) };
            await f.Type(box, half);
            await f.Shell.HandleAsync(new SignInEndedEvent(f.Edits.Data.SessionToken, (_, _, _) => Task.FromResult(SignInAgainResult.SignedIn)), default);
            await f.Settle();
            Assert.Empty(f.Shell.SignInDialogs);
            Assert.Same(box, Keyboard.FocusedElement);
            Assert.Equal(half, box.Text);

            await f.Type(box, whole);
            Assert.Empty(f.Shell.SignInDialogs);
            await f.Leave(box);
            Assert.Single(f.Shell.SignInDialogs);
            await f.Sync();
            Assert.Equal(whole, editor switch
            {
                "days" => f.Edits.Account.Settings.DeleteDelayDays.ToString(),
                "first name" => f.Edits.Account.User.FirstName,
                "name" => f.Stored(1)!.TaskName,
                "date" => f.Stored(1)!.DueDate?.ToShortDateString(),
                _ => f.Edits.Account.Projects.Single(project => project.Id == f.Stored(1)!.ProjectId).ProjectName
            });
        }
        finally { CultureInfo.CurrentCulture = previous; }
    });

    [Fact]
    public Task DaysChangedElsewhereReplaceHalfTypedOnes() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Settings);
        await f.Type(f.DeleteDays, "4");
        var settings = f.Edits.Account.Settings;
        settings.DeleteDelayDays = 60;
        settings.ClientLastUpdated = settings.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(1);
        await f.Sync();
        Assert.Equal("60", f.DeleteDays.Text);
        await f.Leave(f.DeleteDays);
        await f.Sync();
        Assert.Equal(60, f.Edits.Account.Settings.DeleteDelayDays);
    });

    [Fact]
    public Task DaysChangedElsewhereShowInABoxNobodyTypedIn() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Settings);
        var box = f.DeleteDays;
        Keyboard.Focus(box);
        await f.Settle();
        var settings = f.Edits.Account.Settings;
        settings.DeleteDelayDays = 45;
        settings.ClientLastUpdated = settings.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(1);
        await f.Sync();
        Assert.Equal("45", box.Text);
        await f.PressToday(menuHasTheKeyboard: true);
        await f.Sync();
        Assert.Equal(45, f.Edits.Account.Settings.DeleteDelayDays);
    });

    [Fact]
    public Task ATaskDeletedElsewhereGoesWhileItIsBeingRenamed() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox);
        await f.Type(f.TaskName(1), "Half typ");
        f.Edits.Account.Tasks.RemoveAll(task => task.Id == 1);
        await f.Sync();
        Assert.Equal([2], f.Tasks.Select(task => task.Id!.Value));
        Assert.Equal("first task 2", f.TaskName(2).Text);
        Assert.True(await f.Shell.RequestCloseAsync());
        Assert.Equal("first task 2", Assert.Single(f.Edits.Account.Tasks).TaskName);
    });

    // the shell with a menu and one real page, in a window off the screen
    internal sealed class Fixture : IDisposable
    {
        private readonly EventAggregator _events = new();
        private readonly AppState _app = new() { IsAuthenticated = true, AppWindowHeight = 800 };
        private readonly LoggedInUserModel _user = new() { Token = "first", FirstName = "first" };
        private readonly Func<Type, string, object> _getInstance = IoC.GetInstance;
        private readonly List<TaskViewModelBase> _models = [];
        private readonly Window _window = new()
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Width = 1800, Height = 800, Left = -20000, Top = -20000
        };
        private readonly Func<Type, IEnumerable<object>> _getAllInstances = IoC.GetAllInstances;
        private readonly object _taskTemplate = Application.Current.Resources["TaskItem_Template"];
        private FrameworkElement _page = null!;
        internal EditFixture Edits { get; } = new();
        internal CollectionDialogTests.TestShell Shell { get; private set; } = null!;
        internal MenuItem Today { get; } = new() { Header = "Today" };
        internal StackPanel Root { get; } = new();
        internal Window Window => _window;

        internal TextBox FirstName => (TextBox)_page.FindName("firstNameInput");
        internal TextBox LastName => (TextBox)_page.FindName("lastNameInput");
        internal IEnumerable<TaskDisplayModel> Tasks => List.Items.Cast<TaskDisplayModel>();
        internal TaskItemContainerView Page => (TaskItemContainerView)_page;
        internal ListBox List => Page.TaskContainerListBox;

        internal static async Task<Fixture> Open(MainContentView page, Action<SessionApi.Account>? prepare = null, bool wholeWindow = false)
        {
            var f = new Fixture();
            try
            {
                LoadResources();
                f.Edits.DispatchSyncManually();
                prepare?.Invoke(f.Edits.Account);
                await f.Edits.SignIn();
                IoC.GetInstance = (type, _) => f.Create(type);
                f.Shell = new(f.Edits, f._events, f._app, f._user);
                if (page != MainContentView.Inbox) await f.Shell.SwitchMainContentView(page);
                await (wholeWindow ? f.ShowWholeWindow() : f.Show());
                return f;
            }
            catch
            {
                f.Dispose();
                throw;
            }
        }

        private object Create(Type type)
        {
            if (type == typeof(AuthWidgetViewModel)) return new AuthWidgetViewModel(_user, _events, _app, Edits.Data, Edits.State);
            if (type == typeof(NavMenuViewModel)) return new NavMenuViewModel(_events, _app);
            var model = (TaskViewModelBase)Activator.CreateInstance(type, _events, _app, null, Edits.State, Edits.Data, Edits.Helper)!;
            _models.Add(model);
            return model;
        }

        private async Task Show()
        {
            var model = Shell.MainContentPanel!;
            if (model is SettingsViewModel) _page = new SettingsView { DataContext = model };
            else
            {
                var resources = Application.Current.Resources;
                var template = resources["TaskItem_Template"];
                resources["TaskItem_Template"] = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(TaskItemView)) };
                try { _page = new TaskItemContainerView { DataContext = model }; }
                finally { resources["TaskItem_Template"] = template; }
                _page.SetBinding(TaskItemContainerView.ContainerTasksProperty, new Binding(nameof(InboxViewModel.InboxTasks)));
                _page.SetBinding(TaskItemContainerView.ListBoxHeightProperty, new Binding(nameof(TaskViewModelBase.ListBoxHeight)));
            }

            Today.Command = Shell.SwitchToTodayViewCommand;
            Root.Children.Add(new Menu { Items = { Today } });
            Root.Children.Add(_page);
            ((IViewAware)Shell).AttachView(_window);
            ((IViewAware)model).AttachView(_page);
            _window.Content = Root;
            _window.Show();
            await Settle();
        }

        // the app's own window asks before it closes, so its content is shown in the one here
        private async Task ShowWholeWindow()
        {
            LoadWindowResources();
            Application.Current.Resources["TaskItem_Template"] = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(TaskItemView)) };
            IoC.GetAllInstances = _ => [];
            if (!AssemblySource.Instance.Contains(typeof(ShellView).Assembly)) AssemblySource.Instance.Add(typeof(ShellView).Assembly);
            var shell = new ShellView();
            ViewModelBinder.Bind(Shell, shell, null);
            var content = shell.Content;
            shell.Content = null;
            ((IViewAware)Shell).AttachView(_window);
            _window.DataContext = Shell;
            _window.Content = content;
            _window.Show();
            await Settle();
            _page = Descendants<FrameworkElement>(_window).First(part => part is TaskItemContainerView or SettingsView);
        }

        internal async Task Settle()
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Root.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        internal async Task Sync()
        {
            Assert.True(await Edits.Sync.TrySync());
            await Settle();
        }

        internal async Task Type(TextBox box, string text)
        {
            Keyboard.Focus(box);
            await Settle();
            Assert.Same(box, Keyboard.FocusedElement);
            box.SelectAll();
            box.SelectedText = text;
            await Settle();
        }

        // a stand-in: the real menu gives the keyboard back when it can't capture the mouse, as on a desktop that isn't shown
        internal Button GiveMenuTheKeyboard()
        {
            var entry = new Button();
            var menu = new StackPanel { Children = { entry } };
            FocusManager.SetIsFocusScope(menu, true);
            Root.Children.Insert(0, menu);
            Keyboard.Focus(entry);
            Assert.Same(entry, Keyboard.FocusedElement);
            return entry;
        }

        internal async Task PressToday(bool menuHasTheKeyboard)
        {
            if (menuHasTheKeyboard)
            {
                // a press would give the keyboard to the real menu
                GiveMenuTheKeyboard();
                Today.Command.Execute(null);
            }
            else ((IInvokeProvider)new MenuItemAutomationPeer(Today)).Invoke();
            for (int i = 0; i < 50 && Shell.ActiveMainContentView != MainContentView.Today; i++) await Settle();
            Assert.Equal(MainContentView.Today, Shell.ActiveMainContentView);
            Root.Children.Remove(_page);
            await Settle();
        }

        internal void ChangeUserElsewhere(Action<UserModel> change)
        {
            var user = Edits.Account.User;
            change(user);
            user.ClientLastUpdated = user.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(1);
        }

        internal void ChangeElsewhere(int id, Action<TaskModel> change)
        {
            var task = Stored(id)!;
            change(task);
            task.ClientLastUpdated = task.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(1);
        }

        internal async Task Leave(TextBox box)
        {
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(box), null);
            Keyboard.ClearFocus();
            await Settle();
        }

        // the change, and the names in the order the inbox then shows
        internal string[] Apply(Change change)
        {
            var tasks = Edits.Account.Tasks;
            switch (change)
            {
                case Change.NewTaskHere:
                    Edits.Data.AddTask(new() { TaskName = "New here" });
                    return ["first task 1", "first task 2", "first task 3", "New here"];
                case Change.NewTaskElsewhere:
                    tasks.Add(new() { Id = 9, UserId = "first", TaskName = "From the phone", InboxIndex = -1 });
                    return ["From the phone", "first task 1", "first task 2", "first task 3"];
                case Change.SameTaskElsewhere:
                    ChangeElsewhere(2, task => task.Starred = true);
                    return ["first task 1", "first task 2", "first task 3"];
                case Change.OrderElsewhere:
                    ChangeElsewhere(1, task => task.InboxIndex = 2);
                    ChangeElsewhere(2, task => task.InboxIndex = 0);
                    ChangeElsewhere(3, task => task.InboxIndex = 1);
                    return ["first task 2", "first task 3", "first task 1"];
                case Change.OtherTaskDeletedElsewhere:
                    tasks.RemoveAll(task => task.Id == 1);
                    return ["first task 2", "first task 3"];
                default:
                    return ["first task 1", "first task 2", "first task 3"];
            }
        }

        internal TextBox Editor(string name, int id) => name switch { "name" => TaskName(id), "date" => DueDate(id), _ => Project(id) };
        internal TextBox DeleteDays => Descendants<TextBox>(Descendants<NumericUpDown>(_page).Last()).First();
        internal TaskDisplayModel Row(int? id) => Tasks.Single(task => task.Id == id);
        internal TaskModel? Stored(int id) => Edits.Account.Tasks.SingleOrDefault(task => task.Id == id);
        internal TextBox TaskName(int? id) => Descendants<TextBox>(View(id)).First();
        internal TextBox DueDate(int id) => Descendants<TextBox>(Descendants<DatePicker>(View(id)).First()).First();
        internal TextBox Project(int id) => Descendants<TextBox>(Descendants<CollectionPicker>(View(id)).Single(picker => picker.IsProject)).First();

        internal TaskItemView View(int? id) =>
            Descendants<TaskItemView>(List.ItemContainerGenerator.ContainerFromItem(Row(id))).Single();

        internal static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) yield return match;
                foreach (var descendant in Descendants<T>(child)) yield return descendant;
            }
        }

        private static void LoadWindowResources()
        {
            var resources = Application.Current.Resources;
            if (resources.Contains("NavMenuItem_Template")) return;
            resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
            resources["InvertableBooleanToVisibilityConverter"] = new InvertableBooleanToVisibilityConverter();
            foreach (string source in new[] { "Styles/Windows", "Templates/MiniNavMenuTemplate", "Templates/NavMenuItemTemplate" })
                resources.MergedDictionaries.Add(new() { Source = new Uri($"pack://application:,,,/TaskFocusDesktop;component/{source}.xaml") });
        }

        private static void LoadResources()
        {
            TaskEditorCommitTests.LoadResources();
            var resources = Application.Current.Resources;
            if (!resources.Contains("BaseMainContentViewStyle"))
                resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/TaskFocusDesktop;component/Styles/ContentViews.xaml") });
        }

        public void Dispose()
        {
            IoC.GetInstance = _getInstance;
            IoC.GetAllInstances = _getAllInstances;
            Application.Current.Resources["TaskItem_Template"] = _taskTemplate;
            WpfThread.ShellHost.CurrentSession?.Close();
            foreach (var model in _models) model.StopWatchingTaskData();
            _window.Close();
            Edits.Dispose();
        }
    }
}
