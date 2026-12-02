using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WATR.Shared.DTOs;
using WATR.Shared.Models;
using WATR.Web.Data;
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
}
