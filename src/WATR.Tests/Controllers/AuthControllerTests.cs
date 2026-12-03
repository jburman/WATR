using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WATR.Shared.DTOs;
using WATR.Shared.Models;
using WATR.Web.Data;
using WATR.Web.Services;
using Xunit;

namespace WATR.Tests.Controllers;

public class AuthControllerTests : ControllerTestBase
{
    public AuthControllerTests(CustomWebApplicationFactory factory) : base(factory)
    {
    }

    private async Task<UserPassKey> SeedPassKeyAsync(Guid userId, string name)
    {
        var passKey = new UserPassKey
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CredentialId = Guid.NewGuid().ToByteArray(),
            PublicKey = new byte[] { 1, 2, 3, 4 },
            SignatureCounter = 0,
            AaGuid = Guid.Empty,
            Name = name,
            CreatedAt = DateTime.UtcNow
        };

        using var scope = _factory.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<WatrDbContext>>();
        using var db = await dbFactory.CreateDbContextAsync();
        db.UserPassKeys.Add(passKey);
        await db.SaveChangesAsync();

        return passKey;
    }

    [Fact]
    public async Task DevicePairing_EndToEnd_SignsInSecondMachineAndAllowsPasskeyEnrollment()
    {
        var user = await CreateUserAndAuthenticateAsync();
        await SeedPassKeyAsync(user.Id, "Primary Desktop");

        // Machine A creates a pairing code
        var createResponse = await _client.PostAsJsonAsync(
            "/api/auth/pairing/create",
            new CreatePairingCodeRequest { DeviceLabel = "Work Laptop" });

        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var pairing = await createResponse.Content.ReadFromJsonAsync<PairingCodeDto>();
        Assert.NotNull(pairing);
        Assert.False(string.IsNullOrWhiteSpace(pairing!.Code));
        Assert.Equal("Work Laptop", pairing.DeviceLabel);

        // Machine A sees active pairing code
        var listResponse = await _client.GetAsync("/api/auth/pairing");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var active = await listResponse.Content.ReadFromJsonAsync<List<ActivePairingCodeDto>>();
        Assert.NotNull(active);
        Assert.Contains(active!, p => p.Id == pairing.Id && p.DeviceLabel == "Work Laptop");

        // Machine B (unauthenticated browser with cookies enabled) redeems the pairing code
        using var machineB = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        var redeemResponse = await machineB.PostAsJsonAsync(
            "/api/auth/pairing/redeem",
            new RedeemPairingCodeRequest { Code = pairing.Code });

        Assert.Equal(HttpStatusCode.OK, redeemResponse.StatusCode);
        var redeemBody = await redeemResponse.Content.ReadFromJsonAsync<RedeemPairingCodeResponse>();
        Assert.NotNull(redeemBody);
        Assert.Equal(user.Email, redeemBody!.Email);
        Assert.Equal(user.DisplayName, redeemBody.DisplayName);
        Assert.Equal("Work Laptop", redeemBody.SuggestedDeviceName);

        // Machine B now has a valid cookie session and can list passkeys & request passkey add-options
        var machineBPassKeysResp = await machineB.GetAsync("/api/auth/passkeys");
        Assert.Equal(HttpStatusCode.OK, machineBPassKeysResp.StatusCode);
        var machineBPassKeys = await machineBPassKeysResp.Content.ReadFromJsonAsync<List<PassKeyDto>>();
        Assert.NotNull(machineBPassKeys);
        Assert.Single(machineBPassKeys!);
        Assert.Equal("Primary Desktop", machineBPassKeys[0].Name);

        var addOptionsResp = await machineB.PostAsync("/api/auth/passkey/add-options", null);
        Assert.Equal(HttpStatusCode.OK, addOptionsResp.StatusCode);
        var addOptionsJson = await addOptionsResp.Content.ReadAsStringAsync();
        Assert.Contains("challenge", addOptionsJson, StringComparison.OrdinalIgnoreCase);

        // Reusing the same pairing code fails
        var reuseResponse = await machineB.PostAsJsonAsync(
            "/api/auth/pairing/redeem",
            new RedeemPairingCodeRequest { Code = pairing.Code });
        Assert.Equal(HttpStatusCode.BadRequest, reuseResponse.StatusCode);
    }

    [Fact]
    public async Task RevokePairingCode_PreventsRedemption()
    {
        await CreateUserAndAuthenticateAsync();

        var createResponse = await _client.PostAsJsonAsync(
            "/api/auth/pairing/create",
            new CreatePairingCodeRequest { DeviceLabel = "Temp Machine" });
        var pairing = await createResponse.Content.ReadFromJsonAsync<PairingCodeDto>();
        Assert.NotNull(pairing);

        var revokeResponse = await _client.DeleteAsync($"/api/auth/pairing/{pairing!.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);

        using var anonClient = _factory.CreateClient();
        var redeemResponse = await anonClient.PostAsJsonAsync(
            "/api/auth/pairing/redeem",
            new RedeemPairingCodeRequest { Code = pairing.Code });
        Assert.Equal(HttpStatusCode.BadRequest, redeemResponse.StatusCode);
    }

    [Fact]
    public async Task PassKeyManagement_CannotDeleteOnlyPassKey_CanDeleteWhenMultipleExist()
    {
        var user = await CreateUserAndAuthenticateAsync();
        var firstKey = await SeedPassKeyAsync(user.Id, "Desktop");

        // Deleting the only passkey is blocked
        var deleteOnlyResp = await _client.DeleteAsync($"/api/auth/passkeys/{firstKey.Id}");
        Assert.Equal(HttpStatusCode.BadRequest, deleteOnlyResp.StatusCode);
        var error = await deleteOnlyResp.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal("last_passkey", error?.Error);

        // Add a second passkey, then deleting the first succeeds
        var secondKey = await SeedPassKeyAsync(user.Id, "Laptop");

        var deleteFirstResp = await _client.DeleteAsync($"/api/auth/passkeys/{firstKey.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteFirstResp.StatusCode);

        var remaining = await _client.GetFromJsonAsync<List<PassKeyDto>>("/api/auth/passkeys");
        Assert.NotNull(remaining);
        Assert.Single(remaining!);
        Assert.Equal(secondKey.Id, remaining[0].Id);
        Assert.Equal("Laptop", remaining[0].Name);
    }

    [Fact]
    public async Task RegisterOptions_RejectsExistingAccountWithPassKey_AllowsNewAccount()
    {
        var user = await CreateUserAndAuthenticateAsync();
        await SeedPassKeyAsync(user.Id, "Primary");

        using var anonClient = _factory.CreateClient();

        // Existing user (even with different email casing) is rejected with 409 Conflict
        var conflictResp = await anonClient.PostAsJsonAsync(
            "/api/auth/passkey/register-options",
            new RegisterOptionsRequest { Email = user.Email.ToUpperInvariant(), DisplayName = "Hijacker" });

        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        var err = await conflictResp.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal("account_exists", err?.Error);

        // Brand new email succeeds
        var newResp = await anonClient.PostAsJsonAsync(
            "/api/auth/passkey/register-options",
            new RegisterOptionsRequest { Email = $"brandnew-{Guid.NewGuid()}@example.com", DisplayName = "New User" });

        Assert.Equal(HttpStatusCode.OK, newResp.StatusCode);
    }

    [Fact]
    public async Task RefreshToken_DeviceLogin_RefreshAndRevokeLifecycle()
    {
        var user = await CreateUserAndAuthenticateAsync();
        var code = $"9999-{Random.Shared.Next(1000, 9999)}";

        using var anonClient = _factory.CreateClient();
        var initResp = await anonClient.PostAsJsonAsync("/api/auth/device-login-init", new DeviceLoginInitRequest { Code = code });
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var deviceCodeService = scope.ServiceProvider.GetRequiredService<DeviceCodeService>();
            var approved = await deviceCodeService.ApproveAsync(code, user.Id);
            Assert.True(approved);
        }

        var statusResp = await anonClient.GetAsync($"/api/auth/device-login-status?code={code}");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        var status = await statusResp.Content.ReadFromJsonAsync<DeviceLoginStatusResponse>();
        Assert.NotNull(status);
        Assert.Equal("approved", status!.Status);
        Assert.False(string.IsNullOrWhiteSpace(status.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(status.RefreshToken));

        // Verify refresh token is stored hashed (not plaintext)
        using (var scope = _factory.Services.CreateScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<WatrDbContext>>();
            using var db = await dbFactory.CreateDbContextAsync();
            var stored = await db.UserRefreshTokens.FirstOrDefaultAsync(t => t.UserId == user.Id);
            Assert.NotNull(stored);
            Assert.NotEqual(status.RefreshToken, stored!.TokenHash);
            Assert.Null(stored.RevokedAt);
        }

        // Refresh produces a working access token
        var refreshResp = await anonClient.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshTokenRequest { RefreshToken = status.RefreshToken! });
        Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
        var refreshed = await refreshResp.Content.ReadFromJsonAsync<RefreshTokenResponse>();
        Assert.NotNull(refreshed);
        Assert.False(string.IsNullOrWhiteSpace(refreshed!.AccessToken));
        Assert.Equal(status.RefreshToken, refreshed.RefreshToken);

        using var refreshedClient = _factory.CreateClient();
        refreshedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refreshed.AccessToken);
        var meResp = await refreshedClient.GetAsync("/api/v1/user/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        var me = await meResp.Content.ReadFromJsonAsync<UserDto>();
        Assert.Equal(user.Id, me?.Id);

        // Revoking invalidates future refreshes
        var revokeResp = await anonClient.PostAsJsonAsync(
            "/api/auth/revoke",
            new RevokeTokenRequest { RefreshToken = status.RefreshToken! });
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);

        var refreshAfterRevoke = await anonClient.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshTokenRequest { RefreshToken = status.RefreshToken! });
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAfterRevoke.StatusCode);
    }

    [Fact]
    public async Task RefreshToken_ExpiredToken_ReturnsUnauthorized()
    {
        var user = await CreateUserAndAuthenticateAsync();
        var rawToken = "expired-refresh-token-" + Guid.NewGuid().ToString("N");

        using (var scope = _factory.Services.CreateScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<WatrDbContext>>();
            using var db = await dbFactory.CreateDbContextAsync();
            db.UserRefreshTokens.Add(new UserRefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                TokenHash = RefreshTokenService.ComputeHash(rawToken),
                CreatedAt = DateTime.UtcNow.AddDays(-31),
                ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        using var anonClient = _factory.CreateClient();
        var refreshResp = await anonClient.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshTokenRequest { RefreshToken = rawToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResp.StatusCode);
    }

    [Fact]
    public async Task PassKeyService_SameScopedInstance_ReadsFreshLastUsedAtAcrossExternalUpdates()
    {
        var user = await CreateUserAndAuthenticateAsync();
        var seeded = await SeedPassKeyAsync(user.Id, "Desktop");

        // Simulate a long-lived Blazor Server circuit holding one scoped PassKeyService instance
        using var circuitScope = _factory.Services.CreateScope();
        var passKeyService = circuitScope.ServiceProvider.GetRequiredService<PassKeyService>();

        var before = await passKeyService.GetUserPassKeysAsync(user.Id);
        Assert.Single(before);
        Assert.Null(before[0].LastUsedAt);

        // Simulate a passkey login on another request updating LastUsedAt in SQLite
        var expectedUsedAt = new DateTime(2026, 12, 3, 13, 30, 0, DateTimeKind.Utc);
        using (var loginScope = _factory.Services.CreateScope())
        {
            var dbFactory = loginScope.ServiceProvider.GetRequiredService<IDbContextFactory<WatrDbContext>>();
            using var db = await dbFactory.CreateDbContextAsync();
            var pk = await db.UserPassKeys.FirstAsync(p => p.Id == seeded.Id);
            pk.LastUsedAt = expectedUsedAt;
            await db.SaveChangesAsync();
        }

        // Same circuit-scoped PassKeyService must return the updated LastUsedAt (not stale tracked entity)
        var after = await passKeyService.GetUserPassKeysAsync(user.Id);
        Assert.Single(after);
        Assert.Equal(expectedUsedAt, after[0].LastUsedAt);
        Assert.Equal(DateTimeKind.Utc, after[0].LastUsedAt!.Value.Kind);
    }
}
