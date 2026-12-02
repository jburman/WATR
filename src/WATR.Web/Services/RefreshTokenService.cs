using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using WATR.Shared.DTOs;
using WATR.Shared.Models;
using WATR.Web.Data;

namespace WATR.Web.Services;

public class RefreshTokenService
{
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    private readonly WatrDbContext _db;
    private readonly JwtTokenService _jwtService;
    private readonly TimeProvider _timeProvider;

    public RefreshTokenService(WatrDbContext db, JwtTokenService jwtService, TimeProvider? timeProvider = null)
    {
        _db = db;
        _jwtService = jwtService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<string> IssueRefreshTokenAsync(Guid userId)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var rawToken = _jwtService.GenerateRefreshToken();
        var tokenHash = ComputeHash(rawToken);

        var entity = new UserRefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = now.Add(RefreshTokenLifetime)
        };

        _db.UserRefreshTokens.Add(entity);

        // Opportunistically clean up expired/revoked tokens for this user
        var cleanupCutoff = now.AddDays(-1);
        var staleTokens = await _db.UserRefreshTokens
            .Where(t => t.UserId == userId && (t.ExpiresAt <= cleanupCutoff || (t.RevokedAt != null && t.RevokedAt <= cleanupCutoff)))
            .ToListAsync();
        if (staleTokens.Count > 0)
        {
            _db.UserRefreshTokens.RemoveRange(staleTokens);
        }

        await _db.SaveChangesAsync();
        return rawToken;
    }

    public async Task<RefreshTokenResponse?> RefreshAsync(string? refreshToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var tokenHash = ComputeHash(refreshToken.Trim());

        var stored = await _db.UserRefreshTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash);

        if (stored == null || stored.User == null || stored.RevokedAt != null || stored.ExpiresAt <= now)
        {
            return null;
        }

        // Sliding 30-day refresh window
        stored.LastUsedAt = now;
        stored.ExpiresAt = now.Add(RefreshTokenLifetime);
        await _db.SaveChangesAsync();

        var newAccessToken = _jwtService.GenerateAccessToken(stored.User);
        return new RefreshTokenResponse
        {
            AccessToken = newAccessToken,
            RefreshToken = refreshToken.Trim()
        };
    }

    public async Task<bool> RevokeAsync(string? refreshToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var tokenHash = ComputeHash(refreshToken.Trim());

        var stored = await _db.UserRefreshTokens
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash && t.RevokedAt == null);

        if (stored == null)
        {
            return false;
        }

        stored.RevokedAt = now;
        await _db.SaveChangesAsync();
        return true;
    }

    public static string ComputeHash(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexString(bytes);
    }
}
