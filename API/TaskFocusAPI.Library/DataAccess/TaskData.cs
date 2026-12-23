using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public class TaskData : ITaskData
    {
        private readonly ISqlDataAccess _sqlDataAccess;

        public TaskData(ISqlDataAccess sqlDataAccess)
        {
            _sqlDataAccess = sqlDataAccess;
        }

        public async Task<TaskModel> GetTaskByIdAsync(int taskId, string userId)
        {
            var p = new { Id = taskId, UserId = userId };
            var task = (await _sqlDataAccess.LoadDataAsync<TaskModel, dynamic>("dbo.spTask_GetByIdForUser", p, "TaskFocusData")).FirstOrDefault();

            return task;
        }

        public async Task<List<TaskModel>> GetAllTasksForUserAsync(string userId)
        {
            var p = new { Id = userId };
            var userTasks = await _sqlDataAccess.LoadDataAsync<TaskModel, dynamic>("dbo.spTask_GetAllForUser", p, "TaskFocusData");

            return userTasks;
        }

        public async Task<List<TaskModel>> GetInboxTasksForUserAsync(string userId)
        {
            var p = new { Id = userId };
            var userInboxTasks = await _sqlDataAccess.LoadDataAsync<TaskModel, dynamic>("dbo.spTask_GetInboxForUser", p, "TaskFocusData");

            return userInboxTasks;
        }

        public async Task<List<TaskModel>> GetAllProjectTasksByIdAsync(int projectId, string userId)
        {
            var p = new { Id = projectId, UserId = userId };
            var allProjectTasks = await _sqlDataAccess.LoadDataAsync<TaskModel, dynamic>("dbo.spTask_GetAllForProjectIdForUser", p, "TaskFocusData");

            return allProjectTasks;
        }

        public async Task<List<TaskModel>> GetAllContextTasksByIdAsync(int contextId, string userId)
        {
            var p = new { Id = contextId, UserId = userId };
            var allContextTasks = await _sqlDataAccess.LoadDataAsync<TaskModel, dynamic>("dbo.spTask_GetAllForContextIdForUser", p, "TaskFocusData");

            return allContextTasks;
        }

        public async Task<TaskModel> AddTaskAsync(TaskModel newTask, string userId, Guid? createKey = null)
        {
            newTask.UserId = userId;
            // completion dates are UTC, which clients use to count the days a completed task is kept
            if (newTask.Completed) { newTask.DateCompleted = DateTime.UtcNow; }

            var parameters = new DynamicParameters(newTask);
            parameters.Add("CreateKey", createKey);
            var insertedRow = await _sqlDataAccess.LoadDataAsync<TaskModel, DynamicParameters>("dbo.spTask_InsertForUser", parameters, "TaskFocusData");
            return insertedRow.FirstOrDefault();
        }

        public async Task<bool> DeleteTaskAsync(int? taskId, string userId)
        {
            var p = new { Id = taskId, UserId = userId };
            return (await _sqlDataAccess.LoadDataAsync<int, dynamic>("dbo.spTask_DeleteForUser", p, "TaskFocusData")).Single() != 0;
        }

        public async Task<ResourceUpdateResult> UpdateTaskDataAsync(TaskModel frontEndTask, string userId, bool preserveUnchangedName = false)
        {
            if (frontEndTask.Id == null)
            {
                return ResourceUpdateResult.NotFound;
            }

            var dbTask = await GetTaskByIdAsync(frontEndTask.Id.Value, userId);

            if (dbTask == null)
            {
                return ResourceUpdateResult.NotFound;
            }

            // handle DateCompleted/unflagging CleanedUp on removing Completed status
            if (!dbTask.Completed && frontEndTask.Completed) { dbTask.DateCompleted = DateTime.UtcNow; }
            else if (dbTask.Completed && !frontEndTask.Completed) 
            { 
                dbTask.DateCompleted = null;
                frontEndTask.CleanedUp = false;
            }

            // handle general user-editable properties
            dbTask.Completed = frontEndTask.Completed;
            if (!preserveUnchangedName || dbTask.TaskName != frontEndTask.TaskName)
                dbTask.TaskName = frontEndTask.TaskName?.Trim();
            dbTask.DueDate = frontEndTask.DueDate;
            dbTask.Starred = frontEndTask.Starred;

            // handle indices
            dbTask.InboxIndex = frontEndTask.InboxIndex;
            dbTask.ProjectIndex = frontEndTask.ProjectIndex;
            dbTask.ContextIndex = frontEndTask.ContextIndex;
            dbTask.TodayIndex = frontEndTask.TodayIndex;

            // these, while not directly editable, will have been updated (if needed) by the front-end prior to call
            // (user can edit ProjectName and ContextName, which front-end assigns Id props based upon)
            dbTask.ProjectId = frontEndTask.ProjectId;
            dbTask.ContextId = frontEndTask.ContextId;
            dbTask.CleanedUp = frontEndTask.CleanedUp;

            // sync meta-data
            dbTask.ClientLastUpdated = frontEndTask.ClientLastUpdated;
            dbTask.ServerLastUpdated = frontEndTask.ServerLastUpdated;

            dbTask.UserId = userId;
            return (ResourceUpdateResult)(await _sqlDataAccess.LoadDataAsync<int, TaskModel>("dbo.spTask_UpdateForUser", dbTask, "TaskFocusData")).Single();
        }
    }
}
