using System.Security.Cryptography;
using System.Text;
using WATR.Shared.DTOs;

namespace WATR.Web.Services;

public enum PairingRedeemStatus
{
    Success,
    InvalidOrExpired,
    RateLimited
}

public sealed record PairingRedeemResult(
    PairingRedeemStatus Status,
    Guid? UserId = null,
    string? DeviceLabel = null)
{
    public static PairingRedeemResult Succeeded(Guid userId, string? deviceLabel) =>
        new(PairingRedeemStatus.Success, userId, deviceLabel);

    public static PairingRedeemResult Invalid() =>
        new(PairingRedeemStatus.InvalidOrExpired);

    public static PairingRedeemResult RateLimited() =>
        new(PairingRedeemStatus.RateLimited);
}

public class DevicePairingService
{
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const int CodeLength = 8;
    private const int MaxActiveCodesPerUser = 5;
    private const int MaxFailedAttempts = 5;

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _timeProvider;
    private readonly object _lock = new();
    private readonly Dictionary<string, PairingEntry> _entriesByHash = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTime>> _failedAttemptsByClient = new(StringComparer.Ordinal);

    public DevicePairingService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public PairingCodeDto CreatePairingCode(Guid userId, string? deviceLabel = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var sanitizedLabel = NormalizeLabel(deviceLabel);

        lock (_lock)
        {
            PruneExpiredLocked(now);

            var userEntries = _entriesByHash.Values
                .Where(e => e.UserId == userId)
                .OrderBy(e => e.CreatedAt)
                .ToList();

            while (userEntries.Count >= MaxActiveCodesPerUser)
            {
                var oldest = userEntries[0];
                _entriesByHash.Remove(oldest.CodeHash);
                userEntries.RemoveAt(0);
            }

            string rawCode;
            string codeHash;
            do
            {
                rawCode = GenerateRawCode();
                codeHash = ComputeHash(rawCode);
            } while (_entriesByHash.ContainsKey(codeHash));

            var entry = new PairingEntry(
                Id: Guid.NewGuid(),
                UserId: userId,
                CodeHash: codeHash,
                DeviceLabel: sanitizedLabel,
                CreatedAt: now,
                ExpiresAt: now.Add(CodeLifetime));

            _entriesByHash[codeHash] = entry;

            return new PairingCodeDto
            {
                Id = entry.Id,
                Code = FormatCode(rawCode),
                DeviceLabel = entry.DeviceLabel,
                CreatedAt = entry.CreatedAt,
                ExpiresAt = entry.ExpiresAt
            };
        }
    }

    public List<ActivePairingCodeDto> GetActivePairingCodes(Guid userId)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            PruneExpiredLocked(now);

            return _entriesByHash.Values
                .Where(e => e.UserId == userId)
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new ActivePairingCodeDto
                {
                    Id = e.Id,
                    DeviceLabel = e.DeviceLabel,
                    CreatedAt = e.CreatedAt,
                    ExpiresAt = e.ExpiresAt
                })
                .ToList();
        }
    }

    public bool RevokePairingCode(Guid userId, Guid pairingId)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            PruneExpiredLocked(now);

            var match = _entriesByHash.Values.FirstOrDefault(e => e.Id == pairingId && e.UserId == userId);
            if (match == null)
            {
                return false;
            }

            return _entriesByHash.Remove(match.CodeHash);
        }
    }

    public PairingRedeemResult Redeem(string? code, string? clientKey)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var key = string.IsNullOrWhiteSpace(clientKey) ? "unknown" : clientKey.Trim();

        lock (_lock)
        {
            PruneExpiredLocked(now);

            if (IsRateLimitedLocked(key, now))
            {
                return PairingRedeemResult.RateLimited();
            }

            var normalized = NormalizeCode(code);
            if (normalized.Length != CodeLength)
            {
                RecordFailureLocked(key, now);
                return PairingRedeemResult.Invalid();
            }

            var hash = ComputeHash(normalized);
            if (!_entriesByHash.TryGetValue(hash, out var entry) || entry.ExpiresAt <= now)
            {
                _entriesByHash.Remove(hash);
                RecordFailureLocked(key, now);
                return PairingRedeemResult.Invalid();
            }

            // Single-use: consume immediately
            _entriesByHash.Remove(hash);
            _failedAttemptsByClient.Remove(key);

            return PairingRedeemResult.Succeeded(entry.UserId, entry.DeviceLabel);
        }
    }

    private void PruneExpiredLocked(DateTime now)
    {
        List<string>? expiredKeys = null;
        foreach (var kvp in _entriesByHash)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                expiredKeys ??= new List<string>();
                expiredKeys.Add(kvp.Key);
            }
        }

        if (expiredKeys != null)
        {
            foreach (var key in expiredKeys)
            {
                _entriesByHash.Remove(key);
            }
        }

        var cutoff = now.Subtract(RateLimitWindow);
        List<string>? emptyRateLimitKeys = null;
        foreach (var kvp in _failedAttemptsByClient)
        {
            while (kvp.Value.Count > 0 && kvp.Value.Peek() <= cutoff)
            {
                kvp.Value.Dequeue();
            }

            if (kvp.Value.Count == 0)
            {
                emptyRateLimitKeys ??= new List<string>();
                emptyRateLimitKeys.Add(kvp.Key);
            }
        }

        if (emptyRateLimitKeys != null)
        {
            foreach (var key in emptyRateLimitKeys)
            {
                _failedAttemptsByClient.Remove(key);
            }
        }
    }

    private bool IsRateLimitedLocked(string clientKey, DateTime now)
    {
        if (!_failedAttemptsByClient.TryGetValue(clientKey, out var attempts))
        {
            return false;
        }

        var cutoff = now.Subtract(RateLimitWindow);
        while (attempts.Count > 0 && attempts.Peek() <= cutoff)
        {
            attempts.Dequeue();
        }

        return attempts.Count >= MaxFailedAttempts;
    }

    private void RecordFailureLocked(string clientKey, DateTime now)
    {
        if (!_failedAttemptsByClient.TryGetValue(clientKey, out var attempts))
        {
            attempts = new Queue<DateTime>();
            _failedAttemptsByClient[clientKey] = attempts;
        }

        attempts.Enqueue(now);
    }

    private static string GenerateRawCode()
    {
        Span<char> chars = stackalloc char[CodeLength];
        for (int i = 0; i < CodeLength; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }
        return new string(chars);
    }

    private static string FormatCode(string rawCode) =>
        $"{rawCode[..4]}-{rawCode[4..]}";

    private static string NormalizeCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;

        var sb = new StringBuilder(CodeLength);
        foreach (var ch in code)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
        }
        return sb.ToString();
    }

    private static string? NormalizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var trimmed = label.Trim();
        return trimmed.Length > 100 ? trimmed[..100] : trimmed;
    }

    private static string ComputeHash(string normalizedCode)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode));
        return Convert.ToHexString(bytes);
    }

    private sealed record PairingEntry(
        Guid Id,
        Guid UserId,
        string CodeHash,
        string? DeviceLabel,
        DateTime CreatedAt,
        DateTime ExpiresAt);
}
