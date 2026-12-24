using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaskFocusDesktop.CustomControls;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.Views.Components;
using Fixture = TaskFocusDesktop.Tests.TypedTextTests.Fixture;
using MainContentView = TaskFocusDesktop.Utilities.ViewCatalog.MainContentView;

namespace TaskFocusDesktop.Tests;

public sealed class TaskRowTests
{
    private const string LongName =
        "Compare quotes for the kitchen cabinets, the worktop and the new floor, then book a visit to each of the three shops in town";

    [Theory]
    [InlineData(1200)]
    [InlineData(980)]
    [InlineData(810)]
    [InlineData(790)]
    [InlineData(560)]
    [InlineData(400)]
    public Task EveryPartOfARowStaysInView(double width) => WpfThread.Run(async () =>
    {
        using var f = await Open();
        await SetRowWidth(f, width);
        foreach (int id in new[] { 1, 2 })
        {
            var row = new Rect(f.View(id).RenderSize);
            var parts = Places(f, id);
            Assert.All(parts, part => Assert.True(row.Contains(part), $"{part} leaves the row, {row}"));
            Assert.All(parts.Take(3), part => Assert.True(part.Width > 80, $"{part} is too narrow to read"));
            for (int i = 0; i < parts.Length; i++)
                for (int j = 0; j < i; j++)
                    Assert.False(parts[i].IntersectsWith(parts[j]), $"{parts[i]} overlaps {parts[j]}");
            Assert.All(parts[1..3], picker => Assert.Equal(width < 800, picker.Top > parts[0].Bottom));
        }

        var name = f.TaskName(2);
        Assert.True(name.LineCount > 1 && name.ExtentHeight <= name.ViewportHeight + 1, $"{name.LineCount} lines, {name.ExtentHeight} px in {name.ViewportHeight}");
        Assert.True(f.View(2).ActualHeight > f.View(1).ActualHeight);
    });

    [Fact]
    public Task ARowMadeWideAgainGoesBackToOneLine() => WpfThread.Run(async () =>
    {
        using var f = await Open();
        await SetRowWidth(f, 980);
        var wide = Places(f, 1);
        await SetRowWidth(f, 560);
        var narrow = Places(f, 1);
        Assert.True(narrow[1].Top > narrow[0].Bottom && narrow[2].Top > narrow[0].Bottom, "project and context are not under the name");
        await SetRowWidth(f, 980);
        Assert.Equal(wide, Places(f, 1));
    });

    [Fact]
    public Task TheListIsAsTallAsItsRowsUpToTheWindowsLimit() => WpfThread.Run(async () =>
    {
        using var f = await Open();
        var scroll = Fixture.Descendants<ScrollViewer>(f.List).First();
        foreach (double width in new[] { 980, 560 })
        {
            await SetRowWidth(f, width);
            double rows = f.Tasks.Sum(task => ((ListBoxItem)f.List.ItemContainerGenerator.ContainerFromItem(task)).ActualHeight);
            Assert.InRange(f.List.ActualHeight, rows, rows + 10);
            Assert.Equal(0, scroll.ScrollableHeight);
        }

        await ((TaskViewModelBase)f.List.DataContext).HandleAsync(new AppWindowHeightChangedEvent(400), default);
        await f.Settle();
        Assert.Equal(150, f.List.ActualHeight);
        Assert.True(scroll.ScrollableHeight > 0);
    });

    [Fact]
    public Task ALongListsRowsNarrowWithTheWindow() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox, account =>
        {
            for (int id = 3; id <= 40; id++)
                account.Tasks.Add(new() { Id = id, UserId = "first", TaskName = id % 5 == 0 ? LongName : $"first task {id}", InboxIndex = id - 1 });
        });
        var scroll = Fixture.Descendants<ScrollViewer>(f.List).First();
        foreach (var (width, height) in new[] { (900, 700), (450, 400) })
        {
            f.Page.Width = width;
            await ((TaskViewModelBase)f.List.DataContext).HandleAsync(new AppWindowHeightChangedEvent(height), default);
            await f.Settle();
            foreach (var end in new Action[] { scroll.ScrollToTop, scroll.ScrollToBottom })
            {
                end();
                await f.Settle();
                Assert.All(Fixture.Descendants<TaskItemView>(f.List), row => Assert.InRange(row.ActualWidth, scroll.ViewportWidth - 10, scroll.ViewportWidth));
            }
        }
    });

    [Fact]
    public Task DeleteWorksAfterASyncReplacedTheRows() => WpfThread.Run(async () =>
    {
        using var f = await Open();
        f.Edits.Data.AddTask(new() { TaskName = "New task" });
        await f.Settle();
        var old = f.Row(1);
        f.List.SelectedItem = old;
        await f.Sync();
        Assert.NotSame(old, f.Row(1));

        await PressDelete(f, 1);
        Assert.DoesNotContain(f.Tasks, task => task.Id == 1);
        await f.Sync();
        Assert.Null(f.Stored(1));
    });

    [Fact]
    public Task DeleteByKeyboardTakesItsOwnRowNotTheSelectedOne() => WpfThread.Run(async () =>
    {
        using var f = await Open();
        f.List.SelectedItem = f.Row(2);
        await PressDelete(f, 1);
        Assert.Equal([2, 3], f.Tasks.Select(task => task.Id!.Value));
        await f.Sync();
        Assert.Equal([2, 3], f.Edits.Account.Tasks.Select(task => task.Id!.Value));
    });

    [Fact]
    public Task DeletePressedTwiceTakesOnlyItsOwnRow() => WpfThread.Run(async () =>
    {
        using var f = await Open();
        var (delete, row) = (Delete(f, 1).Command, Delete(f, 1).CommandParameter);
        delete.Execute(row);
        delete.Execute(row);
        await f.Sync();
        Assert.Equal([2, 3], f.Tasks.Select(task => task.Id!.Value));
        Assert.Equal([2, 3], f.Edits.Account.Tasks.Select(task => task.Id!.Value));
    });

    [Fact]
    public Task ADraggedRowStaysSelected() => WpfThread.Run(async () =>
    {
        using var f = await Open();
        var dragged = f.Row(1);
        ListBoxItem Item() => (ListBoxItem)f.List.ItemContainerGenerator.ContainerFromItem(dragged);
        Item().IsSelected = true;
        f.Page.IsDragging = true;
        // a drag takes the pointer away from the row, whose hover style then stops selecting it
        Item().IsSelected = false;
        foreach (int target in new[] { 3, 2 })
        {
            int place = f.List.Items.IndexOf(f.Row(target));
            f.Page.PreviewDrag(dragged, f.Row(target));
            await f.Settle();
            Assert.Equal(place, f.List.Items.IndexOf(dragged));
            Assert.Same(dragged, f.List.SelectedItem);
            Assert.True(Item().IsSelected);
        }
    });

    private static Task<Fixture> Open() => Fixture.Open(MainContentView.Inbox, account =>
    {
        account.Tasks[1].TaskName = LongName;
        account.Tasks.Add(new() { Id = 3, UserId = "first", TaskName = "first task 3", InboxIndex = 2 });
    });

    private static async Task SetRowWidth(Fixture f, double width)
    {
        f.Page.Width = Math.Round(width + f.Page.ActualWidth - f.View(1).ActualWidth);
        await f.Settle();
        Assert.Equal(width, f.View(1).ActualWidth, 0.5);
    }

    // name, project, context, date, delete: the tests pick parts by this order
    private static FrameworkElement[] Parts(Fixture f, int id)
    {
        var row = f.View(id);
        var pickers = Fixture.Descendants<CollectionPicker>(row).OrderByDescending(picker => picker.IsProject);
        return [f.TaskName(id), .. pickers, Fixture.Descendants<DatePicker>(row).First(), Delete(f, id)];
    }

    private static Rect[] Places(Fixture f, int id) => Parts(f, id).Select(part => Place(part, f.View(id))).ToArray();

    private static Rect Place(FrameworkElement part, Visual within) => part.TransformToAncestor(within).TransformBounds(new Rect(part.RenderSize));

    private static Button Delete(Fixture f, int id) => Fixture.Descendants<CircularButton>(f.View(id)).Single(button => button.Command != null);

    private static async Task PressDelete(Fixture f, int id)
    {
        var button = Delete(f, id);
        Keyboard.Focus(button);
        await f.Settle();
        Assert.Same(button, Keyboard.FocusedElement);
        button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(button)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        await f.Settle();
    }
}
