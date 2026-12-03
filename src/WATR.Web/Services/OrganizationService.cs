using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using WATR.Shared.DTOs;
using WATR.Shared.Enums;
using WATR.Shared.Models;
using WATR.Web.Data;

namespace WATR.Web.Services;

public class OrganizationService
{
    private readonly IDbContextFactory<WatrDbContext> _dbFactory;
    private readonly TimeProvider _timeProvider;

    public OrganizationService(IDbContextFactory<WatrDbContext> dbFactory, TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<List<OrganizationDto>> GetUserOrganizationsAsync(Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        var memberships = await db.OrganizationMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .Include(m => m.Organization)
            .OrderBy(m => m.Organization!.Name)
            .ToListAsync();

        var orgIds = memberships.Select(m => m.OrganizationId).ToList();
        var memberCounts = await db.OrganizationMembers
            .AsNoTracking()
            .Where(m => orgIds.Contains(m.OrganizationId))
            .GroupBy(m => m.OrganizationId)
            .Select(g => new { OrganizationId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.OrganizationId, x => x.Count);

        return memberships
            .Where(m => m.Organization != null)
            .Select(m => new OrganizationDto
            {
                Id = m.Organization!.Id,
                Name = m.Organization.Name,
                Role = m.Role,
                CreatedByUserId = m.Organization.CreatedByUserId,
                CreatedAt = DateTime.SpecifyKind(m.Organization.CreatedAt, DateTimeKind.Utc),
                MemberCount = memberCounts.GetValueOrDefault(m.OrganizationId, 1)
            })
            .ToList();
    }

    public async Task<Guid?> ResolveActiveOrganizationIdAsync(Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await ResolveActiveOrganizationIdAsync(db, userId);
    }

    internal static async Task<Guid?> ResolveActiveOrganizationIdAsync(WatrDbContext db, Guid userId)
    {
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.LastSelectedOrganizationId })
            .FirstOrDefaultAsync();

        var memberOrgIds = await db.OrganizationMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.Organization!.Name)
            .Select(m => m.OrganizationId)
            .ToListAsync();

        if (memberOrgIds.Count == 0)
        {
            return null;
        }

        if (user?.LastSelectedOrganizationId is Guid lastOrgId && memberOrgIds.Contains(lastOrgId))
        {
            return lastOrgId;
        }

        return memberOrgIds[0];
    }

    public async Task SetLastSelectedOrganizationAsync(Guid userId, Guid? organizationId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        if (organizationId.HasValue)
        {
            var isMember = await db.OrganizationMembers
                .AnyAsync(m => m.OrganizationId == organizationId.Value && m.UserId == userId);

            if (!isMember)
            {
                throw new UnauthorizedAccessException("User is not a member of this organization.");
            }
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId)
            ?? throw new InvalidOperationException("User not found.");

        user.LastSelectedOrganizationId = organizationId;
        await db.SaveChangesAsync();
    }

    public async Task<OrganizationDto> CreateOrganizationAsync(string name, Guid userId)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            throw new ArgumentException("Organization name is required.", nameof(name));
        }
        if (trimmedName.Length > 100)
        {
            throw new ArgumentException("Organization name must be 100 characters or fewer.", nameof(name));
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        using var db = await _dbFactory.CreateDbContextAsync();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId)
            ?? throw new InvalidOperationException("User not found.");

        var org = new Organization
        {
            Id = Guid.CreateVersion7(),
            Name = trimmedName,
            CreatedByUserId = userId,
            CreatedAt = now
        };

        org.Members.Add(new OrganizationMember
        {
            OrganizationId = org.Id,
            UserId = userId,
            Role = OrganizationRole.Admin,
            JoinedAt = now
        });

        db.Organizations.Add(org);

        // Re-assign all personal (unassigned) projects created by this user into the new organization.
        // Tasks and notes belong to their project, so reassigning the projects brings all records along.
        var personalProjects = await db.Projects
            .Where(p => p.OrganizationId == null && p.CreatedByUserId == userId)
            .ToListAsync();

        foreach (var project in personalProjects)
        {
            project.OrganizationId = org.Id;
            project.UpdatedAt = now;
        }

        user.LastSelectedOrganizationId = org.Id;

        await db.SaveChangesAsync();

        return new OrganizationDto
        {
            Id = org.Id,
            Name = org.Name,
            Role = OrganizationRole.Admin,
            CreatedByUserId = org.CreatedByUserId,
            CreatedAt = DateTime.SpecifyKind(org.CreatedAt, DateTimeKind.Utc),
            MemberCount = 1
        };
    }

    public async Task<List<OrganizationMemberDto>> GetOrganizationMembersAsync(Guid organizationId, Guid requestingUserId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        var isMember = await db.OrganizationMembers
            .AnyAsync(m => m.OrganizationId == organizationId && m.UserId == requestingUserId);

        if (!isMember)
        {
            throw new UnauthorizedAccessException("User is not a member of this organization.");
        }

        var members = await db.OrganizationMembers
            .AsNoTracking()
            .Where(m => m.OrganizationId == organizationId)
            .Include(m => m.User)
            .ToListAsync();

        return members
            .Where(m => m.User != null)
            .OrderByDescending(m => m.Role == OrganizationRole.Admin)
            .ThenBy(m => m.User!.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(m => new OrganizationMemberDto
            {
                UserId = m.UserId,
                DisplayName = m.User!.DisplayName,
                Email = m.User.Email,
                Role = m.Role,
                JoinedAt = DateTime.SpecifyKind(m.JoinedAt, DateTimeKind.Utc)
            })
            .ToList();
    }

    public async Task<OrganizationInviteDto> CreateInviteAsync(Guid organizationId, Guid requestingUserId, int expiresInDays = 7, int? maxUses = null)
    {
        if (maxUses.HasValue && maxUses.Value < 1)
        {
            throw new ArgumentException("Max uses must be at least 1 when specified.", nameof(maxUses));
        }

        var clampedDays = Math.Clamp(expiresInDays <= 0 ? 7 : expiresInDays, 1, 90);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        using var db = await _dbFactory.CreateDbContextAsync();

        var membership = await db.OrganizationMembers
            .AsNoTracking()
            .Include(m => m.Organization)
            .Include(m => m.User)
            .FirstOrDefaultAsync(m => m.OrganizationId == organizationId && m.UserId == requestingUserId);

        if (membership == null || membership.Role != OrganizationRole.Admin || membership.Organization == null)
        {
            throw new UnauthorizedAccessException("Only organization admins can create invite links.");
        }

        var invite = new OrganizationInvite
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            Token = GenerateInviteToken(),
            CreatedByUserId = requestingUserId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(clampedDays),
            MaxUses = maxUses,
            UseCount = 0
        };

        db.OrganizationInvites.Add(invite);
        await db.SaveChangesAsync();

        return MapInviteDto(invite, membership.Organization.Name, membership.User?.DisplayName ?? string.Empty, now);
    }

    public async Task<List<OrganizationInviteDto>> GetOrganizationInvitesAsync(Guid organizationId, Guid requestingUserId)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        using var db = await _dbFactory.CreateDbContextAsync();

        var isAdmin = await db.OrganizationMembers
            .AnyAsync(m => m.OrganizationId == organizationId && m.UserId == requestingUserId && m.Role == OrganizationRole.Admin);

        if (!isAdmin)
        {
            throw new UnauthorizedAccessException("Only organization admins can view invite links.");
        }

        var invites = await db.OrganizationInvites
            .AsNoTracking()
            .Where(i => i.OrganizationId == organizationId && i.RevokedAt == null)
            .Include(i => i.Organization)
            .Include(i => i.CreatedBy)
            .OrderByDescending(i => i.CreatedAt)
            .ToListAsync();

        return invites
            .Select(i => MapInviteDto(i, i.Organization?.Name ?? string.Empty, i.CreatedBy?.DisplayName ?? string.Empty, now))
            .Where(i => i.IsActive)
            .ToList();
    }

    public async Task<bool> RevokeInviteAsync(Guid organizationId, Guid inviteId, Guid requestingUserId)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        using var db = await _dbFactory.CreateDbContextAsync();

        var isAdmin = await db.OrganizationMembers
            .AnyAsync(m => m.OrganizationId == organizationId && m.UserId == requestingUserId && m.Role == OrganizationRole.Admin);

        if (!isAdmin)
        {
            throw new UnauthorizedAccessException("Only organization admins can revoke invite links.");
        }

        var invite = await db.OrganizationInvites
            .FirstOrDefaultAsync(i => i.Id == inviteId && i.OrganizationId == organizationId && i.RevokedAt == null);

        if (invite == null)
        {
            return false;
        }

        invite.RevokedAt = now;
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<InvitePreviewDto> GetInvitePreviewAsync(string? token, Guid? currentUserId)
    {
        var trimmed = token?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new InvitePreviewDto { IsValid = false, InvalidReason = "Invite link is invalid." };
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        using var db = await _dbFactory.CreateDbContextAsync();

        var invite = await db.OrganizationInvites
            .AsNoTracking()
            .Include(i => i.Organization)
            .FirstOrDefaultAsync(i => i.Token == trimmed);

        if (invite == null || invite.Organization == null)
        {
            return new InvitePreviewDto { IsValid = false, InvalidReason = "This invite link is invalid or no longer exists." };
        }

        var alreadyMember = currentUserId.HasValue && await db.OrganizationMembers
            .AnyAsync(m => m.OrganizationId == invite.OrganizationId && m.UserId == currentUserId.Value);

        if (alreadyMember)
        {
            return new InvitePreviewDto
            {
                OrganizationId = invite.OrganizationId,
                OrganizationName = invite.Organization.Name,
                IsValid = true,
                IsAlreadyMember = true
            };
        }

        var invalidReason = ValidateInviteState(invite, now);
        return new InvitePreviewDto
        {
            OrganizationId = invite.OrganizationId,
            OrganizationName = invite.Organization.Name,
            IsValid = invalidReason == null,
            InvalidReason = invalidReason,
            IsAlreadyMember = false
        };
    }

    public async Task<OrganizationDto> AcceptInviteAsync(string token, Guid userId)
    {
        var trimmed = token?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("Invite link is invalid.");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        using var db = await _dbFactory.CreateDbContextAsync();

        var invite = await db.OrganizationInvites
            .Include(i => i.Organization)
            .FirstOrDefaultAsync(i => i.Token == trimmed);

        if (invite == null || invite.Organization == null)
        {
            throw new InvalidOperationException("This invite link is invalid or no longer exists.");
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId)
            ?? throw new InvalidOperationException("User not found.");

        var existingMembership = await db.OrganizationMembers
            .FirstOrDefaultAsync(m => m.OrganizationId == invite.OrganizationId && m.UserId == userId);

        if (existingMembership != null)
        {
            user.LastSelectedOrganizationId = invite.OrganizationId;
            await db.SaveChangesAsync();

            var count = await db.OrganizationMembers.CountAsync(m => m.OrganizationId == invite.OrganizationId);
            return new OrganizationDto
            {
                Id = invite.Organization.Id,
                Name = invite.Organization.Name,
                Role = existingMembership.Role,
                CreatedByUserId = invite.Organization.CreatedByUserId,
                CreatedAt = DateTime.SpecifyKind(invite.Organization.CreatedAt, DateTimeKind.Utc),
                MemberCount = count
            };
        }

        var invalidReason = ValidateInviteState(invite, now);
        if (invalidReason != null)
        {
            throw new InvalidOperationException(invalidReason);
        }

        db.OrganizationMembers.Add(new OrganizationMember
        {
            OrganizationId = invite.OrganizationId,
            UserId = userId,
            Role = OrganizationRole.Member,
            JoinedAt = now
        });

        invite.UseCount++;
        user.LastSelectedOrganizationId = invite.OrganizationId;

        await db.SaveChangesAsync();

        var memberCount = await db.OrganizationMembers.CountAsync(m => m.OrganizationId == invite.OrganizationId);
        return new OrganizationDto
        {
            Id = invite.Organization.Id,
            Name = invite.Organization.Name,
            Role = OrganizationRole.Member,
            CreatedByUserId = invite.Organization.CreatedByUserId,
            CreatedAt = DateTime.SpecifyKind(invite.Organization.CreatedAt, DateTimeKind.Utc),
            MemberCount = memberCount
        };
    }

    private static string? ValidateInviteState(OrganizationInvite invite, DateTime now)
    {
        if (invite.RevokedAt != null)
        {
            return "This invite link has been revoked.";
        }
        if (invite.ExpiresAt <= now)
        {
            return "This invite link has expired.";
        }
        if (invite.MaxUses.HasValue && invite.UseCount >= invite.MaxUses.Value)
        {
            return "This invite link has reached its maximum number of uses.";
        }
        return null;
    }

    private static OrganizationInviteDto MapInviteDto(OrganizationInvite invite, string orgName, string createdByName, DateTime now)
    {
        return new OrganizationInviteDto
        {
            Id = invite.Id,
            OrganizationId = invite.OrganizationId,
            OrganizationName = orgName,
            Token = invite.Token,
            CreatedByDisplayName = createdByName,
            CreatedAt = DateTime.SpecifyKind(invite.CreatedAt, DateTimeKind.Utc),
            ExpiresAt = DateTime.SpecifyKind(invite.ExpiresAt, DateTimeKind.Utc),
            MaxUses = invite.MaxUses,
            UseCount = invite.UseCount,
            IsActive = ValidateInviteState(invite, now) == null
        };
    }

    private static string GenerateInviteToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }
}
