using WATR.Shared.DTOs;
using WATR.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace WATR.Web.Services;

public class UserService
{
    private readonly IDbContextFactory<WatrDbContext> _dbFactory;

    public UserService(IDbContextFactory<WatrDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<UserDto?> GetUserAsync(Guid userId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var user = await db.Users.FindAsync(userId);
        if (user == null) return null;

        return new UserDto
        {
            Id = user.Id,
            Email = user.Email,
            DisplayName = user.DisplayName,
            CreatedAt = user.CreatedAt
        };
    }

    public async Task<List<UserDto>> GetAllUsersAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.Users
            .OrderByDescending(u => u.CreatedAt)
            .Select(u => new UserDto
            {
                Id = u.Id,
                Email = u.Email,
                DisplayName = u.DisplayName,
                CreatedAt = u.CreatedAt
            })
            .ToListAsync();
    }

    public async Task<List<UserDto>> GetVisibleUsersAsync(Guid userId, Guid? organizationId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        if (organizationId.HasValue)
        {
            var isMember = await db.OrganizationMembers
                .AnyAsync(m => m.OrganizationId == organizationId.Value && m.UserId == userId);
            if (!isMember) return new List<UserDto>();

            return await db.OrganizationMembers
                .AsNoTracking()
                .Where(m => m.OrganizationId == organizationId.Value && m.User != null)
                .OrderByDescending(m => m.User!.CreatedAt)
                .Select(m => new UserDto
                {
                    Id = m.User!.Id,
                    Email = m.User.Email,
                    DisplayName = m.User.DisplayName,
                    CreatedAt = m.User.CreatedAt
                })
                .ToListAsync();
        }

        return await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new UserDto
            {
                Id = u.Id,
                Email = u.Email,
                DisplayName = u.DisplayName,
                CreatedAt = u.CreatedAt
            })
            .ToListAsync();
    }
}
