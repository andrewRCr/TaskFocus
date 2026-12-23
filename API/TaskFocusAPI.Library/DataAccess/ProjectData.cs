using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public class ProjectData : IProjectData
    {
        private readonly ISqlDataAccess _sqlDataAccess;

        public ProjectData(ISqlDataAccess sqlDataAccess)
        {
            _sqlDataAccess = sqlDataAccess;
        }

        public async Task<ProjectModel> GetProjectByIdAsync(int projectId, string userId)
        {
            var p = new { Id = projectId, UserId = userId };
            var project = (await _sqlDataAccess.LoadDataAsync<ProjectModel, dynamic>("dbo.spProject_GetByIdForUser", p, "TaskFocusData")).FirstOrDefault();

            return project;
        }

        public async Task<List<ProjectModel>> GetAllProjectsForUserAsync(string userId)
        {
            var p = new { Id = userId };
            var projects = await _sqlDataAccess.LoadDataAsync<ProjectModel, dynamic>("dbo.spProject_GetAllForUser", p, "TaskFocusData");

            return projects;
        }

        public async Task<ProjectModel> AddProjectAsync(ProjectModel newProject, string userId, Guid? createKey = null)
        {
            newProject.UserId = userId;
            if (newProject.Completed) { newProject.DateCompleted = DateTime.Now; }

            var parameters = new DynamicParameters(newProject);
            parameters.Add("CreateKey", createKey);
            var insertedRow = await _sqlDataAccess.LoadDataAsync<ProjectModel, DynamicParameters>("dbo.spProject_InsertForUser", parameters, "TaskFocusData");
            return insertedRow.FirstOrDefault();
        }
        public async Task<ResourceUpdateResult> UpdateProjectDataAsync(ProjectModel frontEndProject, string userId)
        {
            if (frontEndProject.Id == null)
            {
                return ResourceUpdateResult.NotFound;
            }

            var dbProject = await GetProjectByIdAsync(frontEndProject.Id.Value, userId);

            if (dbProject == null)
            {
                return ResourceUpdateResult.NotFound;
            }

            if (!dbProject.Completed && frontEndProject.Completed) { dbProject.DateCompleted = DateTime.Now; }
            else if (dbProject.Completed && !frontEndProject.Completed) { dbProject.DateCompleted = null; }

            dbProject.Completed = frontEndProject.Completed;
            dbProject.ProjectName = frontEndProject.ProjectName?.Trim();
            dbProject.DueDate = frontEndProject.DueDate;
            dbProject.OrderIndex = frontEndProject.OrderIndex;

            // these will have been updated by the front-end prior to call
            dbProject.ContextId = frontEndProject.ContextId;

            // sync meta-data
            dbProject.ClientLastUpdated = frontEndProject.ClientLastUpdated;
            dbProject.ServerLastUpdated = frontEndProject.ServerLastUpdated;

            dbProject.UserId = userId;
            return (ResourceUpdateResult)(await _sqlDataAccess.LoadDataAsync<int, ProjectModel>("dbo.spProject_UpdateForUser", dbProject, "TaskFocusData")).Single();
        }

        public async Task<bool> DeleteProjectAsync(int? projectId, string userId)
        {
            var p = new { Id = projectId, UserId = userId };
            return (await _sqlDataAccess.LoadDataAsync<int, dynamic>("dbo.spProject_DeleteForUser", p, "TaskFocusData")).Single() != 0;
        }
    }
}
