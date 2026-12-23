using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public interface IProjectData
    {
        Task<ProjectModel> GetProjectByIdAsync(int projectId, string userId);
        Task<List<ProjectModel>> GetAllProjectsForUserAsync(string userId);
        Task<ProjectModel> AddProjectAsync(ProjectModel newProject, string userId, Guid? createKey = null);
        Task<bool> DeleteProjectAsync(int? projectId, string userId);
        Task<ResourceUpdateResult> UpdateProjectDataAsync(ProjectModel frontEndProject, string userId);
    }
}