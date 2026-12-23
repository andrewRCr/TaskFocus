using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Caliburn.Micro;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.Views.MainContent;

namespace TaskFocusDesktop.Tests;

public sealed class HomeWebLinkTests
{
    private const string Host = "https://taskfocus.andrewcreekmore.dev";
    private const string Email = "user@example.test";

    [Fact]
    public Task RegisterOpensCurrentWebHost() => WpfThread.Run(() =>
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var styles = new ResourceDictionary
        {
            ["BaseMainContentViewStyle"] = new Style(typeof(UserControl)),
            ["HyperLinkStyle"] = new Style(typeof(Hyperlink)),
            ["HyperlinkStyleButton"] = new Style(typeof(Button)),
            ["MaterialDesignFlatButton"] = new Style(typeof(Button)),
            ["accentTextFlatButtonStyle"] = new Style(typeof(Button)),
            ["BackgroundLightGreyBrush"] = Brushes.LightGray,
            ["ForegroundSecondaryBrush"] = Brushes.Gray,
            ["ErrorRedBrush"] = Brushes.Red,
            ["SuccessGreenBrush"] = Brushes.Green,
            ["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter(),
            ["InvertableBooleanToVisibilityConverter"] = new InvertableBooleanToVisibilityConverter(),
            ["IsNullConverterInstance"] = new IsNullConverter()
        };
        resources.Add(styles);
        try
        {
            var view = new HomeView();
            var register = Assert.Single(TextBlocks(view)
                .SelectMany(text => text.Inlines.OfType<Hyperlink>()),
                link => link.NavigateUri?.AbsolutePath == "/register");

            Assert.Equal(Host + "/register", register.NavigateUri.AbsoluteUri);
        }
        finally
        {
            resources.Remove(styles);
        }

        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, "/unconfirmedemail")]
    [InlineData(true, "/unconfirmedupdatedemail")]
    public Task ConfirmationOpensCurrentWebHost(bool updated, string path) => WpfThread.Run(async () =>
    {
        var model = new HomeViewModel(new EventAggregator(), new AppState(), null!);
        var cancellation = TestContext.Current.CancellationToken;

        if (updated)
            await model.HandleAsync(new UnconfirmedUpdatedEmailNotifyEvent(Email), cancellation);
        else
            await ((IHandle<UnconfirmedEmailNotifyEvent>)model).HandleAsync(new(Email), cancellation);

        Assert.Equal(Host + path + "?email=" + Email, model.ConfirmEmailUri);
    });

    private static IEnumerable<TextBlock> TextBlocks(DependencyObject node)
    {
        if (node is TextBlock text)
            yield return text;

        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
        foreach (var descendant in TextBlocks(child))
            yield return descendant;
    }
}
