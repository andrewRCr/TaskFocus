using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class CreateKeyTests(ApiFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Task", false)]
    [InlineData("Project", false)]
    [InlineData("Context", false)]
    [InlineData("Task", true)]
    [InlineData("Project", true)]
    [InlineData("Context", true)]
    public async Task SameKeyReturnsOneStoredRow(string kind, bool concurrent)
    {
        using var client = await fixture.CreateAuthenticatedClientAsync();
        string key = Guid.NewGuid().ToString();
        var body = Body(kind);
        var first = Post(client, kind, body, key);
        var ids = concurrent
            ? await Task.WhenAll(first, Post(client, kind, body, key))
            : [await first, await Post(client, kind, body, key)];
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(ids[0], Id(Assert.Single(await Rows(client, kind))));
    }

    [Theory]
    [InlineData("Task", true)]
    [InlineData("Project", true)]
    [InlineData("Context", true)]
    [InlineData("Task", false)]
    [InlineData("Project", false)]
    [InlineData("Context", false)]
    public async Task SeparateUsersOrUnkeyedRequestsCreateSeparateRows(string kind, bool separateUsers)
    {
        using var first = await fixture.CreateAuthenticatedClientAsync();
        using var second = await fixture.CreateAuthenticatedClientAsync();
        string? key = separateUsers ? Guid.NewGuid().ToString() : null;
        var body = Body(kind);
        int id = await Post(first, kind, body, key);
        Assert.NotEqual(id, await Post(separateUsers ? second : first, kind, body, key));
        Assert.Equal(separateUsers ? 1 : 2, (await Rows(first, kind)).Length);
        Assert.Equal(separateUsers ? 1 : 0, (await Rows(second, kind)).Length);
    }

    [Theory]
    [InlineData("Task", "Project")]
    [InlineData("Task", "Context")]
    [InlineData("Project", "Context")]
    [InlineData("Context", null)]
    public async Task ReplayReturnsCurrentRowEvenAfterItsFormerParentIsDeleted(string kind, string? parent)
    {
        using var client = await fixture.CreateAuthenticatedClientAsync();
        string key = Guid.NewGuid().ToString();
        var original = Body(kind);
        var parentId = parent == null ? null : (int?)await Post(client, parent, Body(parent), null);
        if (parent != null) original[parent + "Id"] = parentId;
        int id = await Post(client, kind, original, key);
        var edited = Body(kind, "Updated name");
        edited["Id"] = id;
        await Write(client, HttpMethod.Put, kind, edited);
        if (parent != null) await Write(client, HttpMethod.Delete, parent, new() { ["Id"] = parentId });

        using var response = await SendPost(client, kind, original, key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var replay = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(id, Id(replay));
        Assert.Equal("Updated name", replay.GetProperty(char.ToLowerInvariant(kind[0]) + kind[1..] + "Name").GetString());
        Assert.Single(await Rows(client, kind));

        await Write(client, HttpMethod.Delete, kind, new() { ["Id"] = id });
        Assert.Empty(await Rows(client, kind));
    }

    [Theory]
    [InlineData("Task", "invalid")]
    [InlineData("Project", "invalid")]
    [InlineData("Context", "invalid")]
    [InlineData("Task", "")]
    [InlineData("Project", "")]
    [InlineData("Context", "")]
    public async Task MalformedKeyIsRejectedWithoutAnInsert(string kind, string key)
    {
        using var client = await fixture.CreateAuthenticatedClientAsync();
        var action = kind == "Context" ? "PostWithResult" : "Post";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(Body(kind).ToJsonString()));
        // TestServer's HTTP client drops an empty header, so set it on the incoming request
        var context = await fixture.Factory.Server.SendAsync(http =>
        {
            http.Request.Method = "POST";
            http.Request.Scheme = "https";
            http.Request.Path = $"/api/{kind}/{action}";
            http.Request.Headers.Authorization = client.DefaultRequestHeaders.Authorization!.ToString();
            http.Request.Headers["Idempotency-Key"] = key;
            http.Request.ContentType = "application/json";
            http.Request.Body = body;
        }, Token);
        Assert.Equal((int)HttpStatusCode.BadRequest, context.Response.StatusCode);
        Assert.Empty(await Rows(client, kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyContextCreateStillReturnsAnEmptySuccess(bool sendKey)
    {
        using var client = await fixture.CreateAuthenticatedClientAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Context/Post")
        {
            Content = JsonContent.Create(Body("Context"))
        };
        if (sendKey) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Token));
        Assert.Single(await Rows(client, "Context"));
    }

    private static JsonObject Body(string kind, string name = "New item") => new() { [kind + "Name"] = name };
    private static int Id(JsonElement row) => row.GetProperty("id").GetInt32();
    private static async Task<JsonElement[]> Rows(HttpClient client, string kind) =>
        (await client.GetFromJsonAsync<JsonElement[]>($"/api/{kind}/GetAll{kind}sForUser", Token))!;

    private static async Task<HttpResponseMessage> SendPost(HttpClient client, string kind, JsonObject body, string? key)
    {
        var action = kind == "Context" ? "PostWithResult" : "Post";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/{kind}/{action}") { Content = JsonContent.Create(body) };
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request, Token);
    }

    private static async Task<int> Post(HttpClient client, string kind, JsonObject body, string? key)
    {
        using var response = await SendPost(client, kind, body, key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Id(await response.Content.ReadFromJsonAsync<JsonElement>(Token));
    }

    private static async Task Write(HttpClient client, HttpMethod method, string kind, JsonObject body)
    {
        string action = method == HttpMethod.Put ? "Put" : "Delete";
        using var request = new HttpRequestMessage(method, $"/api/{kind}/{action}") { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
