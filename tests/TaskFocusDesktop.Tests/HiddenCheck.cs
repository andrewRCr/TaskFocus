namespace TaskFocusDesktop.Tests;

// probe only
public sealed class HiddenCheck
{
    [Fact] public void Passes() => TestContext.Current.TestOutputHelper!.WriteLine("ran");
    [Fact] public void Fails() => Assert.Fail("on purpose: ä");
    [Fact] public void NeverEnds() => Thread.Sleep(Timeout.Infinite);
    [Fact] public Task Hangs() => WpfThread.Run(async () => { using var f = await TypedTextTests.Fixture.Open(TaskFocusDesktop.Utilities.ViewCatalog.MainContentView.Inbox); Thread.Sleep(Timeout.Infinite); });
}
