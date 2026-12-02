using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using WATR.Shared.DTOs;
using WATR.Shared.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace WATR.Cli.Services;

public class ApiClient
{
    private readonly HttpClient _http;
    private readonly ConfigService _config;
    private readonly TokenStore _tokenStore;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public ApiClient(ConfigService config, TokenStore tokenStore, HttpClient? http = null)
    {
        _config = config;
        _tokenStore = tokenStore;

        if (http != null)
        {
            _http = http;
            return;
        }
        
        var configData = _config.Load();
        var serverUrl = configData.ServerUrl;

        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            // Allow fallback to global config only if local is missing?
            // User requested: "remove the code that defaults the server url to localhost... check for the settings file ... fail with a message"
            // So we strictly enforce local or explicit config.
            
            // However, existing global config might be used as a fallback for users who haven't migrated?
            // "do not use the one from the user's profile anymore" - explicit instruction.
            
            throw new Exception("Server URL not configured. Please run 'watr init <SERVER_URL>'.");
        }

        if (!serverUrl.EndsWith("/"))
        {
            serverUrl += "/";
        }

        _http = new HttpClient { BaseAddress = new Uri(serverUrl) };
    }

    public async Task<T> GetAsync<T>(string path)
    {
        using var response = await SendWithAutoRefreshAsync(() => new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/')));
        await EnsureSuccess(response);
        var typeInfo = (JsonTypeInfo<T>)AppJsonContext.Default.GetTypeInfo(typeof(T))!;
        return (await response.Content.ReadFromJsonAsync(typeInfo))!;
    }

    public async Task<T> PutAsync<T>(string path, object body)
    {
        var bodyTypeInfo = AppJsonContext.Default.GetTypeInfo(body.GetType());
        if (bodyTypeInfo == null)
        {
            throw new InvalidOperationException($"Type {body.GetType()} is not registered in AppJsonContext.");
        }

        using var response = await SendWithAutoRefreshAsync(() => new HttpRequestMessage(HttpMethod.Put, path.TrimStart('/'))
        {
            Content = JsonContent.Create(body, bodyTypeInfo)
        });
        await EnsureSuccess(response);
        var typeInfo = (JsonTypeInfo<T>)AppJsonContext.Default.GetTypeInfo(typeof(T))!;
        return (await response.Content.ReadFromJsonAsync(typeInfo))!;
    }

    public async Task<T> PostAsync<T>(string path, object? body = null)
    {
        JsonTypeInfo? bodyTypeInfo = null;
        if (body != null)
        {
            bodyTypeInfo = AppJsonContext.Default.GetTypeInfo(body.GetType());
            if (bodyTypeInfo == null)
            {
                throw new InvalidOperationException($"Type {body.GetType()} is not registered in AppJsonContext.");
            }
        }

        using var response = await SendWithAutoRefreshAsync(() => new HttpRequestMessage(HttpMethod.Post, path.TrimStart('/'))
        {
            Content = body != null ? JsonContent.Create(body, bodyTypeInfo!) : null
        }, allowRefresh: !IsAuthLifecyclePath(path));
        await EnsureSuccess(response);
        var typeInfo = (JsonTypeInfo<T>)AppJsonContext.Default.GetTypeInfo(typeof(T))!;
        return (await response.Content.ReadFromJsonAsync(typeInfo))!;
    }

    public async Task PostAsync(string path, object? body = null)
    {
        JsonTypeInfo? bodyTypeInfo = null;
        if (body != null)
        {
            bodyTypeInfo = AppJsonContext.Default.GetTypeInfo(body.GetType());
            if (bodyTypeInfo == null)
            {
                throw new InvalidOperationException($"Type {body.GetType()} is not registered in AppJsonContext.");
            }
        }

        using var response = await SendWithAutoRefreshAsync(() => new HttpRequestMessage(HttpMethod.Post, path.TrimStart('/'))
        {
            Content = body != null ? JsonContent.Create(body, bodyTypeInfo!) : null
        }, allowRefresh: !IsAuthLifecyclePath(path));
        await EnsureSuccess(response);
    }

    public async Task<T> PatchAsync<T>(string path, object body)
    {
        var bodyTypeInfo = AppJsonContext.Default.GetTypeInfo(body.GetType());
        if (bodyTypeInfo == null)
        {
            throw new InvalidOperationException($"Type {body.GetType()} is not registered in AppJsonContext.");
        }

        using var response = await SendWithAutoRefreshAsync(() => new HttpRequestMessage(HttpMethod.Patch, path.TrimStart('/'))
        {
            Content = JsonContent.Create(body, bodyTypeInfo)
        });
        await EnsureSuccess(response);
        var typeInfo = (JsonTypeInfo<T>)AppJsonContext.Default.GetTypeInfo(typeof(T))!;
        return (await response.Content.ReadFromJsonAsync(typeInfo))!;
    }

    public async Task PatchAsync(string path, object body)
    {
        var bodyTypeInfo = AppJsonContext.Default.GetTypeInfo(body.GetType());
        if (bodyTypeInfo == null)
        {
            throw new InvalidOperationException($"Type {body.GetType()} is not registered in AppJsonContext.");
        }

        using var response = await SendWithAutoRefreshAsync(() => new HttpRequestMessage(HttpMethod.Patch, path.TrimStart('/'))
        {
            Content = JsonContent.Create(body, bodyTypeInfo)
        });
        await EnsureSuccess(response);
    }

    private async Task<HttpResponseMessage> SendWithAutoRefreshAsync(Func<HttpRequestMessage> requestFactory, bool allowRefresh = true)
    {
        var attemptedAccessToken = _tokenStore.LoadTokens()?.AccessToken;
        using var request = CreateAuthorizedRequest(requestFactory, attemptedAccessToken);
        var response = await _http.SendAsync(request);

        if (response.StatusCode != HttpStatusCode.Unauthorized || !allowRefresh)
        {
            return response;
        }

        var refreshed = await TryRefreshTokenAsync(attemptedAccessToken);
        if (!refreshed)
        {
            return response;
        }

        response.Dispose();
        var newAccessToken = _tokenStore.LoadTokens()?.AccessToken;
        using var retryRequest = CreateAuthorizedRequest(requestFactory, newAccessToken);
        return await _http.SendAsync(retryRequest);
    }

    private HttpRequestMessage CreateAuthorizedRequest(Func<HttpRequestMessage> requestFactory, string? accessToken)
    {
        var request = requestFactory();
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        return request;
    }

    private async Task<bool> TryRefreshTokenAsync(string? failedAccessToken)
    {
        await _refreshLock.WaitAsync();
        try
        {
            var stored = _tokenStore.LoadTokens();
            if (stored == null)
            {
                return false;
            }

            // Another concurrent request or CLI/MCP process already refreshed tokens on disk
            if (!string.IsNullOrWhiteSpace(stored.AccessToken) &&
                !string.Equals(stored.AccessToken, failedAccessToken, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(stored.RefreshToken))
            {
                return false;
            }

            using var refreshRequest = new HttpRequestMessage(HttpMethod.Post, "api/auth/refresh")
            {
                Content = JsonContent.Create(
                    new RefreshTokenRequest { RefreshToken = stored.RefreshToken },
                    AppJsonContext.Default.RefreshTokenRequest)
            };

            using var refreshResponse = await _http.SendAsync(refreshRequest);
            if (!refreshResponse.IsSuccessStatusCode)
            {
                return false;
            }

            var refreshed = await refreshResponse.Content.ReadFromJsonAsync(AppJsonContext.Default.RefreshTokenResponse);
            if (refreshed == null || string.IsNullOrWhiteSpace(refreshed.AccessToken))
            {
                return false;
            }

            var nextRefreshToken = string.IsNullOrWhiteSpace(refreshed.RefreshToken)
                ? stored.RefreshToken
                : refreshed.RefreshToken;

            _tokenStore.SaveTokens(refreshed.AccessToken, nextRefreshToken);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private static bool IsAuthLifecyclePath(string path)
    {
        var normalized = path.TrimStart('/');
        return normalized.Equals("api/auth/refresh", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("api/auth/revoke", StringComparison.OrdinalIgnoreCase);
    }

    private async Task EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                var typeInfo = (JsonTypeInfo<ErrorResponse>)AppJsonContext.Default.GetTypeInfo(typeof(ErrorResponse))!;
                var error = await response.Content.ReadFromJsonAsync(typeInfo);
                if (error != null)
                {
                    throw new Exception($"{error.Error}: {error.Message}");
                }
            }
            catch (JsonException) { }

            throw new Exception($"Request failed with status code {response.StatusCode}");
        }
    }
}
