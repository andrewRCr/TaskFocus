using System.Windows.Threading;
using Caliburn.Micro;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class UpdateEmailDialogTests
{
    [Fact]
    public Task SubmitBeforeProfileLoadsShowsFeedbackWithoutCallingApi() => WpfThread.Run(async () =>
    {
        using var fixture = new EditFixture();
        Assert.Null(fixture.Data.GetDataStateCurrentUser());
        var app = new AppState { IsAuthenticated = true, AppWindowHeight = 800 };
        var dialog = new UpdateEmailDialogViewModel(new EventAggregator(), app, null!,
            fixture.State, fixture.Data, fixture.Helper, new LoggedInUserModel());

        Assert.Null(dialog.UpdatedEmailAddress);
        dialog.UpdatedEmailAddress = "new@example.test";
        var requests = fixture.Api.Requests;

        dialog.ProcessSubmitActionCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.True(dialog.IsFeedbackError);
        Assert.Equal("Your profile is still loading. Please try again.", dialog.FeedbackMessage);
        Assert.Equal(requests, fixture.Api.Requests);
    });
}
