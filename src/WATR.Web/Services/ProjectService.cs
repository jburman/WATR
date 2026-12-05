using WATR.Shared.DTOs;
using WATR.Shared.Enums;
using WATR.Shared.Models;
using WATR.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace WATR.Web.Services;

public class ProjectService
{
    private readonly IDbContextFactory<WatrDbContext> _dbFactory;
    private readonly ILogger<ProjectService> _logger;

    public ProjectService(IDbContextFactory<WatrDbContext> dbFactory, ILogger<ProjectService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public static List<string> NormalizeTaskTypes(IEnumerable<string>? requestedTypes, bool includeDefaultSubTypesWhenEmpty = false)
    {
        var list = (requestedTypes ?? Enumerable.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (list.Count == 0 && includeDefaultSubTypesWhenEmpty)
        {
            return new List<string> { "Task", "Epic", "Bug", "Decision" };
        }

        if (!list.Contains("Task", StringComparer.OrdinalIgnoreCase))
        {
            list.Insert(0, "Task");
        }

        if (!list.Contains("Decision", StringComparer.OrdinalIgnoreCase))
        {
            list.Add("Decision");
        }

        return list;
    }

    internal static async Task<bool> HasProjectAccessAsync(WatrDbContext db, Guid projectId, Guid userId)
    {
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.OrganizationId, p.CreatedByUserId })
            .FirstOrDefaultAsync();

        if (project == null) return false;

        if (project.OrganizationId.HasValue)
        {
            return await db.OrganizationMembers.AnyAsync(m =>
                m.OrganizationId == project.OrganizationId.Value && m.UserId == userId);
        }

        return project.CreatedByUserId == userId;
    }

    internal static async Task<bool> CanAdminProjectAsync(WatrDbContext db, Guid projectId, Guid userId)
    {
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.OrganizationId, p.CreatedByUserId })
            .FirstOrDefaultAsync();

        if (project == null) return false;

        if (project.OrganizationId.HasValue)
        {
            var orgMember = await db.OrganizationMembers
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.OrganizationId == project.OrganizationId.Value && m.UserId == userId);

            if (orgMember == null) return false;
            if (orgMember.Role == OrganizationRole.Admin || project.CreatedByUserId == userId) return true;

            return await db.ProjectMembers.AnyAsync(m =>
                m.ProjectId == projectId && m.UserId == userId && m.Role == ProjectRole.Admin);
        }

        return project.CreatedByUserId == userId;
    }

    public async Task<List<ProjectDto>> GetUserProjectsAsync(Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var activeOrgId = await OrganizationService.ResolveActiveOrganizationIdAsync(db, userId);
        return await GetProjectsForScopeAsync(db, userId, activeOrgId);
    }

    public async Task<List<ProjectDto>> GetProjectsForScopeAsync(Guid userId, Guid? organizationId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await GetProjectsForScopeAsync(db, userId, organizationId);
    }

    private static async Task<List<ProjectDto>> GetProjectsForScopeAsync(WatrDbContext db, Guid userId, Guid? organizationId)
    {
        IQueryable<Project> query;
        if (organizationId.HasValue)
        {
            var isMember = await db.OrganizationMembers
                .AnyAsync(m => m.OrganizationId == organizationId.Value && m.UserId == userId);
            if (!isMember) return new List<ProjectDto>();

            query = db.Projects.AsNoTracking().Include(p => p.Organization).Where(p => p.OrganizationId == organizationId.Value);
        }
        else
        {
            query = db.Projects.AsNoTracking().Include(p => p.Organization).Where(p => p.OrganizationId == null && p.CreatedByUserId == userId);
        }

        var projects = await query
            .OrderByDescending(p => p.UpdatedAt)
            .ToListAsync();

        return projects.Select(MapToDto).ToList();
    }

    public async Task<ProjectDto?> GetProjectAsync(Guid projectId, Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        
        var hasAccess = await HasProjectAccessAsync(db, projectId, userId);
        if (!hasAccess) return null;

        var p = await db.Projects.AsNoTracking().Include(x => x.Organization).FirstOrDefaultAsync(x => x.Id == projectId);
        if (p == null) return null;

        return MapToDto(p);
    }

    public async Task<ProjectDto> UpdateProjectAsync(Guid projectId, UpdateProjectRequest request, Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        
        if (!await CanAdminProjectAsync(db, projectId, userId))
        {
            throw new UnauthorizedAccessException("User is not an admin of this project.");
        }

        var project = await db.Projects.Include(p => p.Organization).FirstOrDefaultAsync(p => p.Id == projectId);
        if (project == null) throw new Exception("Project not found");

        // Validate name uniqueness within the project's organization (or creator's personal projects)
        var normalizedName = request.Name.Trim().ToLowerInvariant();
        if (!project.Name.Equals(request.Name.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            var exists = project.OrganizationId.HasValue
                ? await db.Projects.AnyAsync(p => p.OrganizationId == project.OrganizationId && p.Name.ToLower() == normalizedName && p.Id != projectId)
                : await db.Projects.AnyAsync(p => p.OrganizationId == null && p.CreatedByUserId == project.CreatedByUserId && p.Name.ToLower() == normalizedName && p.Id != projectId);
            if (exists) throw new Exception("Project name already exists.");
        }

        // Validate TaskTypes removal
        var currentTypes = NormalizeTaskTypes(project.TaskTypes);
        var newTypes = NormalizeTaskTypes(request.TaskTypes);
        var removedTypes = currentTypes.Except(newTypes, StringComparer.OrdinalIgnoreCase).ToList();

        if (removedTypes.Any())
        {
            // Simplify query for SQLite compatibility in tests
            var allTaskTypes = await db.TaskItems
                .Where(t => t.ProjectId == projectId)
                .Select(t => t.TaskType)
                .ToListAsync();

            var violations = allTaskTypes
                .Where(t => t != null && removedTypes.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Distinct()
                .ToList();

            if (violations.Any())
            {
                // We assume usedTypes elements are not null here because we filtered by removedTypes (strings)
                throw new InvalidOperationException($"Cannot remove task types that are in use: {string.Join(", ", violations)}");
            }
        }

        project.Name = request.Name;
        project.Description = request.Description;
        project.TaskTypes = newTypes;
        project.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync();

        return MapToDto(project);
    }

    public async Task<PaginatedResponse<ProjectDto>> GetUserProjectsPaginatedAsync(Guid userId, int page, int pageSize, Guid? organizationId = null, bool allOrganizations = false)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        IQueryable<Project> query;
        if (allOrganizations && !organizationId.HasValue)
        {
            var memberOrgIds = await db.OrganizationMembers
                .AsNoTracking()
                .Where(m => m.UserId == userId)
                .Select(m => m.OrganizationId)
                .ToListAsync();

            query = db.Projects
                .AsNoTracking()
                .Include(p => p.Organization)
                .Where(p =>
                    (p.OrganizationId != null && memberOrgIds.Contains(p.OrganizationId.Value)) ||
                    (p.OrganizationId == null && p.CreatedByUserId == userId));
        }
        else
        {
            var targetOrgId = organizationId ?? await OrganizationService.ResolveActiveOrganizationIdAsync(db, userId);

            if (targetOrgId.HasValue)
            {
                var isMember = await db.OrganizationMembers
                    .AnyAsync(m => m.OrganizationId == targetOrgId.Value && m.UserId == userId);
                if (!isMember)
                {
                    return new PaginatedResponse<ProjectDto>
                    {
                        Items = new List<ProjectDto>(),
                        Page = page,
                        PageSize = pageSize,
                        TotalCount = 0
                    };
                }

                query = db.Projects.AsNoTracking().Include(p => p.Organization).Where(p => p.OrganizationId == targetOrgId.Value);
            }
            else
            {
                query = db.Projects.AsNoTracking().Include(p => p.Organization).Where(p => p.OrganizationId == null && p.CreatedByUserId == userId);
            }
        }

        var totalCount = await query.CountAsync();
        var rawItems = await query
            .OrderByDescending(p => p.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var items = rawItems.Select(MapToDto).ToList();

        return new PaginatedResponse<ProjectDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<ProjectDto> CreateProjectAsync(CreateProjectRequest request, Guid userId, Guid? organizationId = null, bool useExplicitOrganization = false)
    {
        _logger.LogInformation("Creating project '{Name}' for user {UserId}", request.Name, userId);
        
        using var db = await _dbFactory.CreateDbContextAsync();
        var targetOrgId = useExplicitOrganization
            ? organizationId
            : (organizationId ?? await OrganizationService.ResolveActiveOrganizationIdAsync(db, userId));

        if (targetOrgId.HasValue)
        {
            var isMember = await db.OrganizationMembers
                .AnyAsync(m => m.OrganizationId == targetOrgId.Value && m.UserId == userId);
            if (!isMember)
            {
                throw new UnauthorizedAccessException("User is not a member of the target organization.");
            }
        }

        var normalizedName = request.Name.Trim().ToLowerInvariant();
        var duplicateExists = targetOrgId.HasValue
            ? await db.Projects.AnyAsync(p => p.OrganizationId == targetOrgId.Value && p.Name.ToLower() == normalizedName)
            : await db.Projects.AnyAsync(p => p.OrganizationId == null && p.CreatedByUserId == userId && p.Name.ToLower() == normalizedName);
        if (duplicateExists)
        {
            throw new InvalidOperationException("A project with that name already exists.");
        }

        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            Name = request.Name.Trim(),
            Description = request.Description,
            CreatedByUserId = userId,
            OrganizationId = targetOrgId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            TaskTypes = NormalizeTaskTypes(request.TaskTypes, includeDefaultSubTypesWhenEmpty: true)
        };

        project.Members.Add(new ProjectMember
        {
            UserId = userId,
            Role = ProjectRole.Admin
        });

        db.Projects.Add(project);
        await db.SaveChangesAsync();

        if (targetOrgId.HasValue)
        {
            project.Organization = await db.Organizations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == targetOrgId.Value);
        }

        return MapToDto(project);
    }

    public async Task<List<ProjectMemberDto>> GetProjectMembersAsync(Guid projectId, Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        
        if (!await HasProjectAccessAsync(db, projectId, userId))
        {
            throw new UnauthorizedAccessException("User is not a member of this project.");
        }

        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.OrganizationId, p.CreatedByUserId })
            .FirstAsync();

        if (project.OrganizationId.HasValue)
        {
            return await db.OrganizationMembers
                .AsNoTracking()
                .Where(m => m.OrganizationId == project.OrganizationId.Value && m.User != null)
                .Select(m => new ProjectMemberDto
                {
                    UserId = m.UserId,
                    DisplayName = m.User!.DisplayName,
                    Email = m.User.Email,
                    Role = m.Role == OrganizationRole.Admin ? ProjectRole.Admin : ProjectRole.Member
                })
                .ToListAsync();
        }

        return await db.Users
            .AsNoTracking()
            .Where(u => u.Id == project.CreatedByUserId)
            .Select(u => new ProjectMemberDto
            {
                UserId = u.Id,
                DisplayName = u.DisplayName,
                Email = u.Email,
                Role = ProjectRole.Admin
            })
            .ToListAsync();
    }

    public async Task<List<string>> GetProjectAssigneesAsync(Guid projectId, Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        
        if (!await HasProjectAccessAsync(db, projectId, userId))
        {
            throw new UnauthorizedAccessException("User is not a member of this project.");
        }

        var assignees = await db.TaskItems
            .Where(t => t.ProjectId == projectId && t.AssignedToName != null && t.AssignedToName != "")
            .Select(t => t.AssignedToName!)
            .Distinct()
            .ToListAsync();

        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.OrganizationId, p.CreatedByUserId })
            .FirstAsync();

        List<string> memberNames;
        if (project.OrganizationId.HasValue)
        {
            memberNames = await db.OrganizationMembers
                .AsNoTracking()
                .Where(m => m.OrganizationId == project.OrganizationId.Value && m.User != null)
                .Select(m => m.User!.DisplayName)
                .Distinct()
                .ToListAsync();
        }
        else
        {
            memberNames = await db.Users
                .AsNoTracking()
                .Where(u => u.Id == project.CreatedByUserId)
                .Select(u => u.DisplayName)
                .ToListAsync();
        }

        return assignees
            .Concat(memberNames)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n)
            .ToList();
    }

    private static ProjectDto MapToDto(Project p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Description = p.Description,
        CreatedByUserId = p.CreatedByUserId,
        OrganizationId = p.OrganizationId,
        OrganizationName = p.Organization?.Name,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
        TaskTypes = NormalizeTaskTypes(p.TaskTypes, includeDefaultSubTypesWhenEmpty: true)
    };
}
