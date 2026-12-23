using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusAPI.IntegrationTests;

// the apps' own client library, pointed at the API under test
internal static class RealClient
{
    internal static (DataService Data, DataSyncService Sync) MakeClient(IAPIHelper api, bool saveImmediately = false)
    {
        var mapper = new MapperConfiguration(m =>
        {
            m.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
            m.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
            m.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
            m.CreateMap<UserModel, UserDisplayModel>().ReverseMap();
            m.CreateMap<UserSettingsModel, UserSettingsDisplayModel>().ReverseMap();
        }).CreateMapper();
        var state = new DataState();
        var helper = new DataHelper(mapper, state);
        var users = new UserEndpoint(api);
        var tasks = new TaskEndpoint(api);
        var projects = new ProjectEndpoint(api);
        var contexts = new ContextEndpoint(api);
        var data = new DataService(mapper, helper, state, users, tasks, projects, contexts, NullLogger<DataService>.Instance);
        return (data, new DataSyncService(mapper, helper, state, users, tasks, projects, contexts,
            NullLogger<DataSyncService>.Instance, data, saveImmediately: saveImmediately));
    }

    internal sealed class Session(HttpClient client, string userId) : IAPIHelper
    {
        public HttpClient APIClient => client;
        public string GetLoggedInUserId() => userId;
        public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
        public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
        public void LogOutUser() => throw new NotSupportedException();
    }
}
