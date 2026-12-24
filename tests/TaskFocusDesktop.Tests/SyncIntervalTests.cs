using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class SyncIntervalTests
{
    [Fact]
    public void DesktopDataServiceSyncsEveryMinute()
    {
        var state = Assert.IsType<DataState>(Bootstrapper.CreateDataState());
        using var fixture = new SessionFixture(state: state);

        Assert.Equal(60, fixture.Data.GetSyncIntervalSeconds());
    }
}
