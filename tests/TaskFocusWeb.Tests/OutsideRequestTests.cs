using System.Collections.Concurrent;

namespace TaskFocusWeb.Tests;

public sealed class OutsideRequestTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task OnlyTheFontsComeFromAnotherSite()
    {
        ConcurrentBag<string> hosts = [];
        Page.Request += (_, request) => hosts.Add(new Uri(request.Url).Host);
        await SignIn();
        Assert.Equal("fonts.googleapis.com", Assert.Single(hosts.Distinct(), host => host != new Uri(Page.Url).Host));
    }
}
