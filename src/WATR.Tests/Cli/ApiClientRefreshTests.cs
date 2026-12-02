using System.Net;
using System.Text;
using WATR.Cli.Services;
using WATR.Shared.DTOs;
using Xunit;

namespace WATR.Tests.Cli;

public class ApiClientRefreshTests
{
    private sealed class DelegatingMockHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegatingMockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    [Fact]
    public async Task GetAsync_ExpiredAccessToken_RefreshesOnceAndRetriesSuccessfully()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "watr_refresh_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var config = new ConfigService(Path.Combine(tempDir, "config.json"));
            config.Save(new ConfigData { ServerUrl = "http://localhost:5000" });

            var tokenStore = new TokenStore(Path.Combine(tempDir, "tokens.dat"));
            tokenStore.SaveTokens("expired-access", "valid-refresh");

            int refreshCalls = 0;
            var handler = new DelegatingMockHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/auth/refresh", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref refreshCalls);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"accessToken":"fresh-access","refreshToken":"valid-refresh"}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                if (req.Headers.Authorization?.Parameter == "fresh-access")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"id":"00000000-0000-0000-0000-000000000001","email":"agent@watr.local","displayName":"Agent","createdAt":"2026-10-16T00:00:00Z"}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            });

            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
            var api = new ApiClient(config, tokenStore, http);

            var user = await api.GetAsync<UserDto>("api/v1/user/me");

            Assert.Equal("agent@watr.local", user.Email);
            Assert.Equal(1, refreshCalls);
            Assert.Equal("fresh-access", tokenStore.LoadTokens()?.AccessToken);
            Assert.Equal("valid-refresh", tokenStore.LoadTokens()?.RefreshToken);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ConcurrentRequests_OnExpiredToken_OnlyCallRefreshOnce()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "watr_refresh_concurrent_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var config = new ConfigService(Path.Combine(tempDir, "config.json"));
            config.Save(new ConfigData { ServerUrl = "http://localhost:5000" });

            var tokenStore = new TokenStore(Path.Combine(tempDir, "tokens.dat"));
            tokenStore.SaveTokens("expired-access", "valid-refresh");

            int refreshCalls = 0;
            var handler = new DelegatingMockHandler(async (req, ct) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/auth/refresh", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref refreshCalls);
                    await Task.Delay(50, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"accessToken":"fresh-access","refreshToken":"valid-refresh"}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                if (req.Headers.Authorization?.Parameter == "fresh-access")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"id":"00000000-0000-0000-0000-000000000001","email":"agent@watr.local","displayName":"Agent","createdAt":"2026-10-16T00:00:00Z"}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            });

            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
            var api = new ApiClient(config, tokenStore, http);

            var tasks = Enumerable.Range(0, 5)
                .Select(_ => api.GetAsync<UserDto>("api/v1/user/me"))
                .ToArray();

            var results = await Task.WhenAll(tasks);

            Assert.All(results, u => Assert.Equal("agent@watr.local", u.Email));
            Assert.Equal(1, refreshCalls);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task GetAsync_WhenRefreshFails_ThrowsUnauthorizedWithoutLooping()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "watr_refresh_fail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var config = new ConfigService(Path.Combine(tempDir, "config.json"));
            config.Save(new ConfigData { ServerUrl = "http://localhost:5000" });

            var tokenStore = new TokenStore(Path.Combine(tempDir, "tokens.dat"));
            tokenStore.SaveTokens("expired-access", "revoked-refresh");

            int refreshCalls = 0;
            var handler = new DelegatingMockHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/auth/refresh", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref refreshCalls);
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            });

            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
            var api = new ApiClient(config, tokenStore, http);

            var ex = await Assert.ThrowsAsync<Exception>(() => api.GetAsync<UserDto>("api/v1/user/me"));
            Assert.Contains("Unauthorized", ex.Message);
            Assert.Equal(1, refreshCalls);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }
}
