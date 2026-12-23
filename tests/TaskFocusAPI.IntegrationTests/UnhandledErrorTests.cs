using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TaskFocusAPI.Library.DataAccess;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class UnhandledErrorTests(ApiFixture fixture)
{
    private const string Detail = "Fixture task store detail.";

    [Theory]
    [InlineData("GET", "/api/Task/GetAllTasksForUser")]
    [InlineData("POST", "/api/Task/Post")]
    [InlineData("PUT", "/api/Task/Put")]
    [InlineData("DELETE", "/api/Task/Delete")]
    public async Task UnhandledErrorReachesTheWebAppAsAServerErrorWithoutDetails(string method, string path)
    {
        var ct = TestContext.Current.CancellationToken;
        using var signedIn = await fixture.CreateAuthenticatedClientAsync();
        await using var factory = fixture.CreateFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddTransient(OpenBrokenTaskStore)));
        // strict transport security skips localhost
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://api.example.invalid") });
        client.DefaultRequestHeaders.Authorization = signedIn.DefaultRequestHeaders.Authorization;
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Origin", TaskFocusApiFactory.AppUrl);
        if (method != "GET") request.Content = JsonContent.Create(new { Id = 1, TaskName = "Fixture task" });

        using var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        // a browser hides a response without this header, and the web app then reports no connection
        Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.True(response.Headers.Contains("Strict-Transport-Security"));
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(Detail, body);
        Assert.DoesNotContain(nameof(TaskStoreException), body);
        Assert.DoesNotContain(nameof(OpenBrokenTaskStore), body);
    }

    private static ITaskData OpenBrokenTaskStore(IServiceProvider services) => throw new TaskStoreException(Detail);

    private sealed class TaskStoreException(string message) : Exception(message);
}
