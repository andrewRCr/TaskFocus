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
    public class ProjectController : ControllerBase
    {
        private const int MaxProjectNameLength = 128;
        private readonly IProjectData _projectData;

        public ProjectController(IProjectData projectData)
        {
            _projectData = projectData;
        }

        [HttpGet("{projectId}")]
        public async Task<ActionResult<ProjectModel>> GetProjectById(int projectId)
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var project = await _projectData.GetProjectByIdAsync(projectId, userId);
            return project == null ? NoContent() : project;
        }

        [HttpGet]
        public async Task<List<ProjectModel>> GetAllProjectsForUser()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _projectData.GetAllProjectsForUserAsync(userId);
        }

        [HttpPost]
        public async Task<ActionResult<ProjectModel>> Post(ProjectModel newProject)
        {
            // SQL Server allows excess trailing spaces on insert
            if (newProject.ProjectName == null || newProject.ProjectName.TrimEnd(' ').Length > MaxProjectNameLength)
            {
                return BadRequest();
            }

            if (!CreateKeyHeader.TryRead(Request, out var createKey)) return BadRequest();
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var insertedProject = await _projectData.AddProjectAsync(newProject, userId, createKey);
            return insertedProject == null ? BadRequest() : insertedProject;
        }

        [HttpPut]
        public async Task<IActionResult> Put(ProjectModel updatedProject)
        {
            if (updatedProject.Id is null or <= 0 || updatedProject.ProjectName == null ||
                updatedProject.ProjectName.Trim().Length > MaxProjectNameLength)
            {
                return BadRequest();
            }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _projectData.UpdateProjectDataAsync(updatedProject, userId) switch
            {
                ResourceUpdateResult.Updated => Ok(),
                ResourceUpdateResult.InvalidParent => BadRequest(),
                _ => NotFound()
            };
        }

        [HttpDelete]
        public async Task<IActionResult> Delete(ProjectModel projectToDelete)
        {
            if (projectToDelete.Id is null or <= 0) { return BadRequest(); }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            await _projectData.DeleteProjectAsync(projectToDelete.Id, userId);
            return Ok();
        }
    }
}
