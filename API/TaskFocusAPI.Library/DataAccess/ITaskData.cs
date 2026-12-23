using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.DataAccess
{
    public interface ITaskData
    {
        Task<TaskModel> GetTaskByIdAsync(int taskId, string userId);
        Task<List<TaskModel>> GetAllTasksForUserAsync(string userId);
        Task<List<TaskModel>> GetInboxTasksForUserAsync(string userId);
        Task<TaskModel> AddTaskAsync(TaskModel newTask, string userId, Guid? createKey = null);
        Task<bool> DeleteTaskAsync(int? taskId, string userId);
        Task<ResourceUpdateResult> UpdateTaskDataAsync(TaskModel frontEndTask, string userId, bool preserveUnchangedName = false);
        Task<List<TaskModel>> GetAllProjectTasksByIdAsync(int projectId, string userId);
        Task<List<TaskModel>> GetAllContextTasksByIdAsync(int contextId, string userId);
    }
}