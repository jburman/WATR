using Fido2NetLib;
using Fido2NetLib.Objects;
using WATR.Shared.DTOs;
using WATR.Shared.Models;
using WATR.Web.Data;
using Microsoft.EntityFrameworkCore;
using System.Text;

namespace WATR.Web.Services;

public enum DeletePassKeyResult
{
    Deleted,
    NotFound,
    LastPassKeyNotAllowed
}

public class PassKeyService
{
    private readonly IFido2 _fido2;
    private readonly WatrDbContext _db;

    public PassKeyService(IFido2 fido2, WatrDbContext db)
    {
        _fido2 = fido2;
        _db = db;
    }

    public CredentialCreateOptions MakeCredentialOptions(User user, List<PublicKeyCredentialDescriptor> existingKeys)
    {
        var authenticatorSelection = new AuthenticatorSelection
        {
            ResidentKey = ResidentKeyRequirement.Required,
            UserVerification = UserVerificationRequirement.Preferred
        };

        var fidoUser = new Fido2User
        {
            DisplayName = user.DisplayName,
            Name = user.Email,
            Id = Encoding.UTF8.GetBytes(user.Email)
        };

        return _fido2.RequestNewCredential(new RequestNewCredentialParams
        {
            User = fidoUser,
            ExcludeCredentials = existingKeys,
            AuthenticatorSelection = authenticatorSelection,
            AttestationPreference = AttestationConveyancePreference.None
        });
    }

    public async Task<UserPassKey> CreatePassKeyAsync(User user, AuthenticatorAttestationRawResponse response, CredentialCreateOptions options, string? name = null)
    {
        var success = await _fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
        {
            AttestationResponse = response,
            OriginalOptions = options,
            IsCredentialIdUniqueToUserCallback = async (args, cancellationToken) => true
        });

        if (success == null)
        {
            throw new Exception("Failed to verify credential");
        }

        var sanitizedName = NormalizeName(name);
        if (string.IsNullOrEmpty(sanitizedName))
        {
            var existingCount = await _db.UserPassKeys.CountAsync(pk => pk.UserId == user.Id);
            sanitizedName = $"Passkey {existingCount + 1}";
        }

        var passKey = new UserPassKey
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            CredentialId = success.Id,
            PublicKey = success.PublicKey,
            SignatureCounter = success.SignCount,
            AaGuid = success.AaGuid,
            Name = sanitizedName,
            CreatedAt = DateTime.UtcNow
        };

        _db.UserPassKeys.Add(passKey);
        await _db.SaveChangesAsync();

        return passKey;
    }

    public async Task<List<PassKeyDto>> GetUserPassKeysAsync(Guid userId)
    {
        var passKeys = await _db.UserPassKeys
            .Where(pk => pk.UserId == userId)
            .OrderBy(pk => pk.CreatedAt)
            .ToListAsync();

        return passKeys
            .Select((pk, idx) => new PassKeyDto
            {
                Id = pk.Id,
                Name = string.IsNullOrWhiteSpace(pk.Name) ? $"Passkey {idx + 1}" : pk.Name,
                CreatedAt = pk.CreatedAt,
                LastUsedAt = pk.LastUsedAt
            })
            .ToList();
    }

    public async Task<CredentialCreateOptions> MakeAddCredentialOptionsAsync(Guid userId)
    {
        var user = await _db.Users
            .Include(u => u.PassKeys)
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
        {
            throw new InvalidOperationException("User not found.");
        }

        var existingKeys = user.PassKeys
            .Select(pk => new PublicKeyCredentialDescriptor(pk.CredentialId))
            .ToList();

        return MakeCredentialOptions(user, existingKeys);
    }

    public async Task<PassKeyDto> AddPassKeyAsync(Guid userId, AuthenticatorAttestationRawResponse response, CredentialCreateOptions options, string? name = null)
    {
        var user = await _db.Users.FindAsync(userId);
        if (user == null)
        {
            throw new InvalidOperationException("User not found.");
        }

        var passKey = await CreatePassKeyAsync(user, response, options, name);
        return new PassKeyDto
        {
            Id = passKey.Id,
            Name = passKey.Name,
            CreatedAt = passKey.CreatedAt,
            LastUsedAt = passKey.LastUsedAt
        };
    }

    public async Task<DeletePassKeyResult> DeletePassKeyAsync(Guid userId, Guid passKeyId)
    {
        var passKeys = await _db.UserPassKeys
            .Where(pk => pk.UserId == userId)
            .ToListAsync();

        var target = passKeys.FirstOrDefault(pk => pk.Id == passKeyId);
        if (target == null)
        {
            return DeletePassKeyResult.NotFound;
        }

        if (passKeys.Count <= 1)
        {
            return DeletePassKeyResult.LastPassKeyNotAllowed;
        }

        _db.UserPassKeys.Remove(target);
        await _db.SaveChangesAsync();
        return DeletePassKeyResult.Deleted;
    }

    public async Task<AssertionOptions> MakeAssertionOptionsAsync(string email)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var user = await _db.Users
            .Include(u => u.PassKeys)
            .FirstOrDefaultAsync(u => u.Email.ToLower() == normalizedEmail);

        if (user == null)
        {
            throw new Exception("User not found");
        }

        var existingCredentials = user.PassKeys
            .Select(pk => new PublicKeyCredentialDescriptor(pk.CredentialId))
            .ToList();

        return _fido2.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = existingCredentials,
            UserVerification = UserVerificationRequirement.Preferred
        });
    }

    public async Task<User> VerifyAssertionAsync(AuthenticatorAssertionRawResponse response, AssertionOptions options)
    {
        byte[] credentialId = response.RawId;
        
        var passKey = await _db.UserPassKeys
            .Include(pk => pk.User)
            .FirstOrDefaultAsync(pk => pk.CredentialId == credentialId);

        if (passKey == null || passKey.User == null)
        {
            throw new Exception("Credential not found");
        }

        var success = await _fido2.MakeAssertionAsync(new MakeAssertionParams
        {
            AssertionResponse = response,
            OriginalOptions = options,
            StoredPublicKey = passKey.PublicKey,
            StoredSignatureCounter = passKey.SignatureCounter,
            IsUserHandleOwnerOfCredentialIdCallback = async (args, cancellationToken) => true
        });

        if (success == null)
        {
            throw new Exception("Failed to verify assertion");
        }

        // Update counter
        passKey.SignatureCounter = success.SignCount;
        passKey.LastUsedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return passKey.User;
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var trimmed = name.Trim();
        return trimmed.Length > 100 ? trimmed[..100] : trimmed;
    }
}
