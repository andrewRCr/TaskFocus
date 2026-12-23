using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    [Authorize]
    public class TaskController : ControllerBase
    {
        private readonly ITaskData _taskData;

        public TaskController(ITaskData taskData)
        {
            _taskData = taskData;
        }

        [HttpGet("{taskId}")]
        public async Task<ActionResult<TaskModel>> GetTaskById(int taskId)
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var task = await _taskData.GetTaskByIdAsync(taskId, userId);
            return task == null ? NoContent() : task;
        }

        [HttpGet]
        public async Task<List<TaskModel>> GetAllTasksForUser()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _taskData.GetAllTasksForUserAsync(userId);
        }

        [HttpGet]
        public async Task<List<TaskModel>> GetInboxTasksForUser()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _taskData.GetInboxTasksForUserAsync(userId);
        }

        [HttpGet("{projectId}")]
        public async Task<List<TaskModel>> GetAllProjectTasksById(int projectId)
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _taskData.GetAllProjectTasksByIdAsync(projectId, userId);
        }

        [HttpGet("{contextId}")]
        public async Task<List<TaskModel>> GetAllContextTasksById(int contextId)
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _taskData.GetAllContextTasksByIdAsync(contextId, userId);
        }

        [HttpPost]
        public async Task<ActionResult<TaskModel>> Post(TaskModel newTask)
        {
            if (newTask.TaskName == null) { return BadRequest(); }

            if (!CreateKeyHeader.TryRead(Request, out var createKey)) return BadRequest();
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var insertedTask = await _taskData.AddTaskAsync(newTask, userId, createKey);
            return insertedTask == null ? BadRequest() : insertedTask;
        }

        [HttpPut]
        public async Task<IActionResult> Put(TaskModel updatedTask, [FromQuery] bool preserveUnchangedName = false)
        {
            if (updatedTask.Id is null or <= 0 || updatedTask.TaskName == null) { return BadRequest(); }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _taskData.UpdateTaskDataAsync(updatedTask, userId, preserveUnchangedName) switch
            {
                ResourceUpdateResult.Updated => Ok(),
                ResourceUpdateResult.InvalidParent => BadRequest(),
                _ => NotFound()
            };
        }

        [HttpDelete]
        public async Task<IActionResult> Delete(TaskModel taskToDelete)
        {
            if (taskToDelete.Id is null or <= 0) { return BadRequest(); }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            await _taskData.DeleteTaskAsync(taskToDelete.Id, userId);
            return Ok();
        }
    }
}
