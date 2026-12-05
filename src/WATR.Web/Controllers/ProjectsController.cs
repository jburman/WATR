using WATR.Shared.DTOs;
using WATR.Web.Services;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace WATR.Web.Controllers;

public class ProjectsController : ApiControllerBase
{
    private readonly ProjectService _projectService;
    private readonly ILogger<ProjectsController> _logger;

    public ProjectsController(ProjectService projectService, ILogger<ProjectsController> logger)
    {
        _projectService = projectService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<PaginatedResponse<ProjectDto>>> GetProjects(int page = 1, int pageSize = 20, [FromQuery] Guid? organizationId = null, [FromQuery] bool allOrganizations = false)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userIdStr == null) return Unauthorized();
        var userId = Guid.Parse(userIdStr);

        var result = await _projectService.GetUserProjectsPaginatedAsync(userId, page, pageSize, organizationId, allOrganizations);
        return result;
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<ProjectDto>> GetProject(Guid id)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userIdStr == null) return Unauthorized();
        var userId = Guid.Parse(userIdStr);

        var project = await _projectService.GetProjectAsync(id, userId);
        if (project == null) return NotFound();

        return project;
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<ProjectDto>> UpdateProject(Guid id, UpdateProjectRequest request)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userIdStr == null) return Unauthorized();
        var userId = Guid.Parse(userIdStr);

        try
        {
            var project = await _projectService.UpdateProjectAsync(id, request, userId);
            return project;
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (Exception ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPost]
    public async Task<ActionResult<ProjectDto>> CreateProject(CreateProjectRequest request, [FromQuery] Guid? organizationId = null)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userIdStr == null) return Unauthorized();
        var userId = Guid.Parse(userIdStr);

        try
        {
            var project = await _projectService.CreateProjectAsync(request, userId, organizationId, useExplicitOrganization: organizationId.HasValue);
            return CreatedAtAction(nameof(GetProjects), new { id = project.Id }, project);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new ErrorResponse { Error = "conflict", Message = ex.Message });
        }
    }
}
