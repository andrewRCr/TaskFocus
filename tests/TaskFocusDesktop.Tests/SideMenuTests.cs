using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.Views.SidePanel;
using Fixture = TaskFocusDesktop.Tests.TypedTextTests.Fixture;
using MainContentView = TaskFocusDesktop.Utilities.ViewCatalog.MainContentView;

namespace TaskFocusDesktop.Tests;

public sealed class SideMenuTests
{
    [Fact]
    public Task TheClosedMenuLeavesItsSpaceToThePageAndKeepsItsIcons() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox, wholeWindow: true);
        double width = f.Page.ActualWidth;
        var names = Fixture.Descendants<NavMenuView>(f.Window).Single();
        Assert.True(names.IsVisible);
        Assert.DoesNotContain(MenuItems(f), IsMarkedOnItsIcon);

        await ClickMenuButton(f);
        Assert.Equal(width + 250, f.Page.ActualWidth, 1.0);
        Assert.False(names.IsVisible);
        var icons = MenuItems(f);
        Assert.Equal(["Inbox", "Today", "Projects", "Contexts", "Completed", "Settings"], icons.Select(icon => icon.Header));
        Assert.Equal("Inbox", Assert.Single(icons, IsMarkedOnItsIcon).Header);

        await ClickMenuButton(f);
        Assert.Equal(width, f.Page.ActualWidth, 1.0);
        Assert.True(names.IsVisible);
    });

    [Fact]
    public Task TheClosedMenusIconsHaveNames() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox, wholeWindow: true);
        await ClickMenuButton(f);
        Assert.All(MenuItems(f), icon =>
        {
            Assert.Equal(icon.Header, new MenuItemAutomationPeer(icon).GetName());
            Assert.Equal(icon.Header, ((Border)icon.Template.FindName("MenuItemBorder", icon)).ToolTip);
        });
        Assert.Equal("Open or close the menu", new ButtonAutomationPeer(MenuButton(f)).GetName());
    });

    [Theory]
    [InlineData(MainContentView.Projects)]
    [InlineData(MainContentView.Contexts)]
    public Task AnIconBringsItsListBackAndKeepsWhatWasPicked(MainContentView page) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox, wholeWindow: true);
        await ClickMenuButton(f);
        await ClickIcon(f, page);
        var list = Fixture.Descendants<ListBox>(f.Window).Single(list => list.Name == "subNavMenuListBox");
        Assert.True(list.IsVisible);

        list.SelectedIndex = 0;
        await f.Settle();
        var model = f.Shell.MainContentPanel;
        string? Picked() => model is ProjectsViewModel projects ? projects.FocusedProjectName : ((ContextsViewModel)model!).FocusedContextName;
        string? picked = Picked();
        Assert.NotNull(picked);

        await ClickMenuButton(f);
        Assert.False(list.IsVisible);
        await ClickIcon(f, page);
        Assert.True(list.IsVisible);
        Assert.Same(model, f.Shell.MainContentPanel);
        Assert.Equal(picked, Picked());
    });

    [Theory]
    [InlineData("name", "Half", "Half typed")]
    [InlineData("first name", "Half", "Half typed")]
    [InlineData("days", "4", "45")]
    public Task TheMenuButtonLeavesHalfTypedTextAlone(string editor, string half, string whole) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(editor == "name" ? MainContentView.Inbox : MainContentView.Settings, wholeWindow: true);
        var box = editor switch { "days" => f.DeleteDays, "first name" => f.FirstName, _ => f.TaskName(1) };
        string? Stored() => editor switch
        {
            "days" => f.Edits.Account.Settings.DeleteDelayDays.ToString(),
            "first name" => f.Edits.Account.User.FirstName,
            _ => f.Stored(1)!.TaskName
        };
        string? before = Stored();
        await f.Type(box, half);
        for (int clicks = 1; clicks <= 2; clicks++)
        {
            await ClickMenuButton(f);
            Assert.Same(box, Keyboard.FocusedElement);
            Assert.Equal(half, box.Text);
            Assert.Equal(clicks == 2, f.Shell.IsMenuOpen);
        }

        await f.Sync();
        Assert.Equal(before, Stored());
        await f.Type(box, whole);
        await f.Leave(box);
        await f.Sync();
        Assert.Equal(whole, Stored());
    });

    private static List<MenuItem> MenuItems(Fixture f) => Fixture.Descendants<MenuItem>(f.Window).Where(item => item.IsVisible).ToList();

    // the names have no such strip: theirs is another template's
    private static bool IsMarkedOnItsIcon(MenuItem item) => item.Template.FindName("ClosedMenuIndicator", item) is UIElement { IsVisible: true };

    private static Button MenuButton(Fixture f) =>
        Fixture.Descendants<Button>(f.Window).Single(button => button.Name == "MenuButton");

    private static async Task ClickMenuButton(Fixture f)
    {
        var button = MenuButton(f);
        foreach (var part in new[] { UIElement.PreviewMouseLeftButtonDownEvent, UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeftButtonUpEvent })
        {
            var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = part };
            button.RaiseEvent(click);
            if (click.Handled && part == UIElement.PreviewMouseLeftButtonDownEvent) break;
        }

        await f.Settle();
    }

    private static async Task ClickIcon(Fixture f, MainContentView page)
    {
        var icon = MenuItems(f).Single(item => item.Header is string name && name == page.ToString());
        ((IInvokeProvider)new MenuItemAutomationPeer(icon)).Invoke();
        for (int i = 0; i < 50 && !(f.Shell.IsMenuOpen && f.Shell.ActiveMainContentView == page); i++) await f.Settle();
        Assert.Equal(page, f.Shell.ActiveMainContentView);
        await f.Settle();
    }
}
