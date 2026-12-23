using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.API
{
    public interface ITaskEndpoint
    {
        Task<TaskModel?> GetTaskById(int taskId);
        Task<List<TaskModel>> GetAllTasksForUser();
        Task<TaskModel> AddTask(TaskModel task, string userId, Guid? createKey = null);
        Task DeleteTask(TaskModel task);
        Task UpdateTask(TaskModel task, bool preserveUnchangedName = false);
    }
}