using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WATR.Shared.DTOs;
using WATR.Web.Services;

namespace WATR.Web.Controllers;

[Authorize(AuthenticationSchemes = "Cookies,Bearer")]
[Route("api/v1/[controller]")]
[ApiController]
public class OrganizationsController : ControllerBase
{
    private readonly OrganizationService _organizationService;

    public OrganizationsController(OrganizationService organizationService)
    {
        _organizationService = organizationService;
    }

    [HttpGet]
    public async Task<ActionResult<List<OrganizationDto>>> GetOrganizations()
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        return Ok(await _organizationService.GetUserOrganizationsAsync(userId.Value));
    }

    [HttpPost]
    public async Task<ActionResult<OrganizationDto>> CreateOrganization([FromBody] CreateOrganizationRequest request)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            var org = await _organizationService.CreateOrganizationAsync(request.Name, userId.Value);
            return Created($"/api/v1/organizations/{org.Id}", org);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ErrorResponse { Error = "bad_request", Message = ex.Message });
        }
    }

    [HttpPost("select")]
    public async Task<IActionResult> SelectOrganization([FromBody] SelectOrganizationRequest request)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            await _organizationService.SetLastSelectedOrganizationAsync(userId.Value, request.OrganizationId);
            return NoContent();
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ErrorResponse { Error = "forbidden", Message = ex.Message });
        }
    }

    [HttpGet("{id:guid}/members")]
    public async Task<ActionResult<List<OrganizationMemberDto>>> GetMembers(Guid id)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            return Ok(await _organizationService.GetOrganizationMembersAsync(id, userId.Value));
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ErrorResponse { Error = "forbidden", Message = ex.Message });
        }
    }

    [HttpGet("{id:guid}/invites")]
    public async Task<ActionResult<List<OrganizationInviteDto>>> GetInvites(Guid id)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            return Ok(await _organizationService.GetOrganizationInvitesAsync(id, userId.Value));
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ErrorResponse { Error = "forbidden", Message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/invites")]
    public async Task<ActionResult<OrganizationInviteDto>> CreateInvite(Guid id, [FromBody] CreateOrganizationInviteRequest? request = null)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            var invite = await _organizationService.CreateInviteAsync(
                id,
                userId.Value,
                request?.ExpiresInDays ?? 7,
                request?.MaxUses);
            return Ok(invite);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ErrorResponse { Error = "forbidden", Message = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ErrorResponse { Error = "bad_request", Message = ex.Message });
        }
    }

    [HttpDelete("{id:guid}/invites/{inviteId:guid}")]
    public async Task<IActionResult> RevokeInvite(Guid id, Guid inviteId)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            var revoked = await _organizationService.RevokeInviteAsync(id, inviteId, userId.Value);
            return revoked ? NoContent() : NotFound();
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ErrorResponse { Error = "forbidden", Message = ex.Message });
        }
    }

    [AllowAnonymous]
    [HttpGet("invites/{token}")]
    public async Task<ActionResult<InvitePreviewDto>> PreviewInvite(string token)
    {
        var userId = GetCurrentUserId();
        return Ok(await _organizationService.GetInvitePreviewAsync(token, userId));
    }

    [HttpPost("invites/{token}/accept")]
    public async Task<ActionResult<OrganizationDto>> AcceptInvite(string token)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            var org = await _organizationService.AcceptInviteAsync(token, userId.Value);
            return Ok(org);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new ErrorResponse { Error = "invalid_invite", Message = ex.Message });
        }
    }

    private Guid? GetCurrentUserId()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(userIdStr, out var userId) ? userId : null;
    }
}
