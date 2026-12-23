using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Security.Claims;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    [Authorize]
    public class ContextController : ControllerBase
    {
        private const int DataTruncation = 8152;
        private const int VerboseDataTruncation = 2628;
        private readonly IContextData _contextData;

        public ContextController(IContextData contextData)
        {
            _contextData = contextData;
        }

        [HttpGet("{contextId}")]
        public async Task<ActionResult<ContextModel>> GetContextById(int contextId)
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var context = await _contextData.GetContextByIdAsync(contextId, userId);
            return context == null ? NoContent() : context;
        }

        [HttpGet]
        public async Task<List<ContextModel>> GetAllContextsForUser()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return await _contextData.GetAllContextsForUserAsync(userId);
        }

        [HttpPost]
        public Task<IActionResult> Post(ContextModel newContext) => CreateContextAsync(newContext, includeResult: false);

        [HttpPost]
        public Task<IActionResult> PostWithResult(ContextModel newContext) => CreateContextAsync(newContext, includeResult: true);

        private async Task<IActionResult> CreateContextAsync(ContextModel newContext, bool includeResult)
        {
            if (newContext.ContextName == null) { return BadRequest(); }
            Guid? createKey = null;
            if (includeResult && !CreateKeyHeader.TryRead(Request, out createKey)) return BadRequest();

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            try
            {
                var insertedContext = await _contextData.AddContextAsync(newContext, userId, createKey);
                return includeResult ? Ok(insertedContext) : new EmptyResult();
            }
            catch (SqlException ex) when (ex.Number is DataTruncation or VerboseDataTruncation)
            {
                return BadRequest();
            }
        }

        [HttpPut]
        public async Task<IActionResult> Put(ContextModel updatedContext)
        {
            if (updatedContext.Id is null or <= 0 || updatedContext.ContextName == null)
            {
                return BadRequest();
            }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            try
            {
                return await _contextData.UpdateContextDataAsync(updatedContext, userId) ? Ok() : NotFound();
            }
            catch (SqlException ex) when (ex.Number is DataTruncation or VerboseDataTruncation)
            {
                return BadRequest();
            }
        }

        [HttpDelete]
        public async Task<IActionResult> Delete(ContextModel contextToDelete)
        {
            if (contextToDelete.Id is null or <= 0) { return BadRequest(); }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            await _contextData.DeleteContextAsync(contextToDelete.Id, userId);
            return Ok();
        }
    }
}
