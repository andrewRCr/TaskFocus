using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using TaskFocusAPI.Models;

namespace TaskFocusAPI.IntegrationTests
{
    [Collection(ApiCollection.Name)]
    public sealed class AdminUserListTests(ApiFixture fixture)
    {
        private const string ExistingRoute = "/api/User/GetAllUsers/Admin/GetAllUsers";
        private const string ClientRoute = "/api/User/Admin/GetAllUsers";

        [Theory]
        [InlineData(ExistingRoute)]
        [InlineData(ClientRoute)]
        public async Task AdminCanListUsers(string route)
        {
            const string adminRole = "Admin";
            var user = await fixture.CreateUserAsync();
            await using (var scope = fixture.Factory.Services.CreateAsyncScope())
            {
                var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
                if (!await roles.RoleExistsAsync(adminRole))
                {
                    Assert.True((await roles.CreateAsync(new IdentityRole(adminRole))).Succeeded);
                }

                var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
                var trackedUser = await users.FindByIdAsync(user.Id);
                Assert.NotNull(trackedUser);
                Assert.True((await users.AddToRoleAsync(trackedUser, adminRole)).Succeeded);
            }

            using var client = await fixture.CreateAuthenticatedClientAsync(user);
            using var response = await client.GetAsync(route, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var returned = await response.Content.ReadFromJsonAsync<List<ApplicationUserModel>>(TestContext.Current.CancellationToken);
            Assert.NotNull(returned);
            var admin = Assert.Single(returned, entry => entry.Id == user.Id);
            Assert.Contains(adminRole, admin.Roles.Values);
        }

        [Theory]
        [InlineData(ExistingRoute)]
        [InlineData(ClientRoute)]
        public async Task OrdinaryUserCannotListUsers(string route)
        {
            using var client = await fixture.CreateAuthenticatedClientAsync();
            using var response = await client.GetAsync(route, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        [Theory]
        [InlineData(ExistingRoute)]
        [InlineData(ClientRoute)]
        public async Task UnauthenticatedRequestCannotListUsers(string route)
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync(route, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}
