using WATR.Web.Services;
using Xunit;

namespace WATR.Tests.Services;

public class DevicePairingServiceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset start) => _utcNow = start;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public void CreateAndRedeem_ValidCode_SucceedsOnceAndNormalizesInput()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var service = new DevicePairingService(time);
        var userId = Guid.NewGuid();

        var created = service.CreatePairingCode(userId, "  Work Laptop  ");

        Assert.Matches("^[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{4}-[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{4}$", created.Code);
        Assert.Equal("Work Laptop", created.DeviceLabel);
        Assert.Equal(time.GetUtcNow().UtcDateTime.Add(DevicePairingService.CodeLifetime), created.ExpiresAt);
        Assert.Single(service.GetActivePairingCodes(userId));

        // Redeem lowercase without dash and with spaces
        var sloppyInput = "  " + created.Code.Replace("-", " ").ToLowerInvariant() + "  ";
        var result = service.Redeem(sloppyInput, "10.0.0.1");

        Assert.Equal(PairingRedeemStatus.Success, result.Status);
        Assert.Equal(userId, result.UserId);
        Assert.Equal("Work Laptop", result.DeviceLabel);
        Assert.Empty(service.GetActivePairingCodes(userId));

        // Second redeem of the same code must fail (single-use)
        var secondResult = service.Redeem(created.Code, "10.0.0.2");
        Assert.Equal(PairingRedeemStatus.InvalidOrExpired, secondResult.Status);
    }

    [Fact]
    public void Redeem_ExpiredCode_ReturnsInvalidAndPrunes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var service = new DevicePairingService(time);
        var userId = Guid.NewGuid();

        var created = service.CreatePairingCode(userId, "Expired Box");
        time.Advance(DevicePairingService.CodeLifetime + TimeSpan.FromSeconds(1));

        var result = service.Redeem(created.Code, "10.0.0.1");

        Assert.Equal(PairingRedeemStatus.InvalidOrExpired, result.Status);
        Assert.Empty(service.GetActivePairingCodes(userId));
    }

    [Fact]
    public void RevokePairingCode_OnlyOwnerCanRevoke_AndPreventsRedeem()
    {
        var service = new DevicePairingService();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        var created = service.CreatePairingCode(ownerId, "Laptop");

        Assert.False(service.RevokePairingCode(otherUserId, created.Id));
        Assert.True(service.RevokePairingCode(ownerId, created.Id));
        Assert.False(service.RevokePairingCode(ownerId, created.Id));

        var result = service.Redeem(created.Code, "10.0.0.1");
        Assert.Equal(PairingRedeemStatus.InvalidOrExpired, result.Status);
    }

    [Fact]
    public void CreatePairingCode_EnforcesMaxActivePerUser()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var service = new DevicePairingService(time);
        var userId = Guid.NewGuid();

        var codes = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            codes.Add(service.CreatePairingCode(userId, $"Device {i + 1}").Code);
        }

        Assert.Equal(5, service.GetActivePairingCodes(userId).Count);

        // First code was evicted
        Assert.Equal(PairingRedeemStatus.InvalidOrExpired, service.Redeem(codes[0], "10.0.0.1").Status);
        // Latest code still works
        Assert.Equal(PairingRedeemStatus.Success, service.Redeem(codes[5], "10.0.0.2").Status);
    }

    [Fact]
    public void Redeem_TooManyFailures_RateLimitsPerClientUntilWindowExpires()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var service = new DevicePairingService(time);
        var userId = Guid.NewGuid();
        var valid = service.CreatePairingCode(userId, "Target");

        for (int i = 0; i < 5; i++)
        {
            var invalid = service.Redeem("AAAA-BBBB", "attacker-ip");
            Assert.Equal(PairingRedeemStatus.InvalidOrExpired, invalid.Status);
        }

        // 6th attempt from same client is rate-limited even with a valid code
        Assert.Equal(PairingRedeemStatus.RateLimited, service.Redeem(valid.Code, "attacker-ip").Status);

        // Different client is not rate-limited and can still redeem the untouched valid code
        var otherResult = service.Redeem(valid.Code, "legit-ip");
        Assert.Equal(PairingRedeemStatus.Success, otherResult.Status);

        // After rate limit window passes, client is unblocked
        var fresh = service.CreatePairingCode(userId, "Fresh");
        time.Advance(DevicePairingService.RateLimitWindow + TimeSpan.FromSeconds(1));
        var fresh2 = service.CreatePairingCode(userId, "Fresh 2");
        Assert.Equal(PairingRedeemStatus.Success, service.Redeem(fresh2.Code, "attacker-ip").Status);
    }
}
