using Fido2NetLib;
using Fido2NetLib.Objects;
using WATR.Shared.DTOs;
using WATR.Shared.Models;
using WATR.Web.Data;
using WATR.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;

namespace WATR.Web.Controllers;

[Route("api/auth")]
[ApiController]
public class AuthController : ControllerBase
{
    private const string WebOrApiAuthSchemes = "Cookies,Bearer";

    private readonly PassKeyService _passKeyService;
    private readonly DeviceCodeService _deviceCodeService;
    private readonly DevicePairingService _devicePairingService;
    private readonly RefreshTokenService _refreshTokenService;
    private readonly WatrDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AuthController> _logger;
    private readonly IConfiguration _configuration;

    public AuthController(
        PassKeyService passKeyService,
        DeviceCodeService deviceCodeService,
        DevicePairingService devicePairingService,
        RefreshTokenService refreshTokenService,
        WatrDbContext db,
        IMemoryCache cache,
        ILogger<AuthController> logger,
        IConfiguration configuration)
    {
        _passKeyService = passKeyService;
        _deviceCodeService = deviceCodeService;
        _devicePairingService = devicePairingService;
        _refreshTokenService = refreshTokenService;
        _db = db;
        _cache = cache;
        _logger = logger;
        _configuration = configuration;
    }

    private bool IsEmailAllowed(string email)
    {
        var allowed = _configuration.GetSection("AllowedSignups").Get<string[]>();
        // If config section is missing or empty, assume all are allowed (or secure by default? Prompt implies "control who can signup").
        // "If someone tries to signup with an email that's not in the list, then it should give them a generic 'Signups are currently closed' message"
        // This implies strict filtering if the list exists. 
        if (allowed == null || allowed.Length == 0) return true; 
        
        return allowed.Contains(email, StringComparer.OrdinalIgnoreCase);
    }

    [HttpPost("passkey/register-options")]
    public async Task<IActionResult> RegisterOptions([FromBody] RegisterOptionsRequest request)
    {
        var email = request.Email.Trim();
        _logger.LogInformation("RegisterOptions: Email={Email}", email);
        
        if (!IsEmailAllowed(email))
        {
            _logger.LogWarning("RegisterOptions: Email {Email} not in AllowedSignups", email);
            return BadRequest(new ErrorResponse { Error = "forbidden", Message = "Signups are currently closed." });
        }

        try
        {
            var normalizedEmail = email.ToLowerInvariant();
            var user = await _db.Users
                .Include(u => u.PassKeys)
                .FirstOrDefaultAsync(u => u.Email.ToLower() == normalizedEmail);

            if (user != null && user.PassKeys.Any())
            {
                _logger.LogWarning("RegisterOptions: Account already exists for {Email}", email);
                return Conflict(new ErrorResponse
                {
                    Error = "account_exists",
                    Message = "An account with this email already exists. Sign in with your passkey or pair this machine from an already-signed-in device."
                });
            }

            if (user == null)
            {
                user = new User
                {
                    Id = Guid.NewGuid(),
                    Email = email,
                    DisplayName = request.DisplayName.Trim(),
                    CreatedAt = DateTime.UtcNow
                };
                // We don't save yet, wait for successful registration
            }

            var existingKeys = user.PassKeys
                .Select(pk => new PublicKeyCredentialDescriptor(pk.CredentialId))
                .ToList();

            var options = _passKeyService.MakeCredentialOptions(user, existingKeys);

            _cache.Set($"reg_options_{normalizedEmail}", options, TimeSpan.FromMinutes(5));

            return Ok(options);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RegisterOptions Error");
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("passkey/register")]
    public async Task<IActionResult> Register([FromBody] AuthenticatorAttestationRawResponse response, [FromQuery] string email, [FromQuery] string displayName)
    {
        var trimmedEmail = email.Trim();
        var normalizedEmail = trimmedEmail.ToLowerInvariant();
        _logger.LogInformation("Register: Email={Email}, DisplayName={DisplayName}", trimmedEmail, displayName);
        
        if (!IsEmailAllowed(trimmedEmail))
        {
            _logger.LogWarning("Register: Email {Email} not in AllowedSignups", trimmedEmail);
            return BadRequest(new ErrorResponse { Error = "forbidden", Message = "Signups are currently closed." });
        }

        try
        {
            if (!_cache.TryGetValue($"reg_options_{normalizedEmail}", out CredentialCreateOptions? options) || options == null)
            {
                _logger.LogWarning("Register: Options not found for {Email}", trimmedEmail);
                return BadRequest("Registration options not found or expired");
            }

            var user = await _db.Users
                .Include(u => u.PassKeys)
                .FirstOrDefaultAsync(u => u.Email.ToLower() == normalizedEmail);

            if (user != null && user.PassKeys.Any())
            {
                _logger.LogWarning("Register: Account already exists for {Email}", trimmedEmail);
                return Conflict(new ErrorResponse
                {
                    Error = "account_exists",
                    Message = "An account with this email already exists. Sign in with your passkey or pair this machine from an already-signed-in device."
                });
            }

            if (user == null)
            {
                user = new User
                {
                    Id = Guid.NewGuid(),
                    Email = trimmedEmail,
                    DisplayName = displayName.Trim(),
                    CreatedAt = DateTime.UtcNow
                };
                _db.Users.Add(user);
                await _db.SaveChangesAsync();
            }

            await _passKeyService.CreatePassKeyAsync(user, response, options);

            _cache.Remove($"reg_options_{normalizedEmail}");

            _logger.LogInformation("Register: Success for {Email}", trimmedEmail);
            return Ok();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Register Error");
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("passkey/login-options")]
    public async Task<IActionResult> LoginOptions([FromBody] LoginOptionsRequest request)
    {
        var email = request.Email.Trim();
        var normalizedEmail = email.ToLowerInvariant();
        _logger.LogInformation("LoginOptions: Email={Email}", email);
        
        if (!IsEmailAllowed(email))
        {
            _logger.LogWarning("LoginOptions: Email {Email} not in AllowedSignups", email);
            return BadRequest(new ErrorResponse { Error = "forbidden", Message = "Signups are currently closed." });
        }

        try
        {
            var options = await _passKeyService.MakeAssertionOptionsAsync(email);
            _cache.Set($"login_options_{normalizedEmail}", options, TimeSpan.FromMinutes(5));
            return Ok(options);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LoginOptions Error");
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("passkey/login")]
    public async Task<IActionResult> Login([FromBody] AuthenticatorAssertionRawResponse response, [FromQuery] string email)
    {
        var trimmedEmail = email.Trim();
        var normalizedEmail = trimmedEmail.ToLowerInvariant();
        _logger.LogInformation("Login: Email={Email}", trimmedEmail);
        try
        {
            if (!_cache.TryGetValue($"login_options_{normalizedEmail}", out AssertionOptions? options) || options == null)
            {
                _logger.LogWarning("Login: Options not found for {Email}", trimmedEmail);
                return BadRequest("Login options not found or expired");
            }

            var user = await _passKeyService.VerifyAssertionAsync(response, options);

            await SignInCookieAsync(user);

            _cache.Remove($"login_options_{normalizedEmail}");

            _logger.LogInformation("Login: Success for {Email}, UserId={UserId}", trimmedEmail, user.Id);
            return Ok();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login Error");
            return BadRequest(ex.Message);
        }
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpPost("pairing/create")]
    public IActionResult CreatePairingCode([FromBody] CreatePairingCodeRequest? request)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        var pairing = _devicePairingService.CreatePairingCode(userId.Value, request?.DeviceLabel);
        _logger.LogInformation("CreatePairingCode: Created PairingId={PairingId} for UserId={UserId}", pairing.Id, userId.Value);
        return Ok(pairing);
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpGet("pairing")]
    public IActionResult GetActivePairingCodes()
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        var codes = _devicePairingService.GetActivePairingCodes(userId.Value);
        return Ok(codes);
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpDelete("pairing/{id:guid}")]
    public IActionResult RevokePairingCode(Guid id)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        var removed = _devicePairingService.RevokePairingCode(userId.Value, id);
        return removed ? NoContent() : NotFound();
    }

    [AllowAnonymous]
    [HttpPost("pairing/redeem")]
    public async Task<IActionResult> RedeemPairingCode([FromBody] RedeemPairingCodeRequest request)
    {
        var clientKey = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "local";
        var result = _devicePairingService.Redeem(request.Code, clientKey);

        if (result.Status == PairingRedeemStatus.RateLimited)
        {
            _logger.LogWarning("RedeemPairingCode: Rate limited Client={Client}", clientKey);
            return StatusCode(StatusCodes.Status429TooManyRequests, new ErrorResponse
            {
                Error = "rate_limited",
                Message = "Too many invalid pairing attempts. Please wait a few minutes and try again."
            });
        }

        if (result.Status != PairingRedeemStatus.Success || result.UserId == null)
        {
            _logger.LogWarning("RedeemPairingCode: Invalid or expired code from Client={Client}", clientKey);
            return BadRequest(new ErrorResponse
            {
                Error = "invalid_code",
                Message = "Pairing code is invalid or has expired."
            });
        }

        var user = await _db.Users.FindAsync(result.UserId.Value);
        if (user == null)
        {
            return BadRequest(new ErrorResponse
            {
                Error = "invalid_code",
                Message = "Pairing code is invalid or has expired."
            });
        }

        await SignInCookieAsync(user);
        _logger.LogInformation("RedeemPairingCode: Signed in UserId={UserId} on new device", user.Id);

        return Ok(new RedeemPairingCodeResponse
        {
            Email = user.Email,
            DisplayName = user.DisplayName,
            SuggestedDeviceName = result.DeviceLabel
        });
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpGet("passkeys")]
    public async Task<ActionResult<List<PassKeyDto>>> GetPassKeys()
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        var passKeys = await _passKeyService.GetUserPassKeysAsync(userId.Value);
        return Ok(passKeys);
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpPost("passkey/add-options")]
    public async Task<IActionResult> AddPassKeyOptions()
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            var options = await _passKeyService.MakeAddCredentialOptionsAsync(userId.Value);
            _cache.Set($"add_passkey_options_{userId.Value}", options, TimeSpan.FromMinutes(5));
            return Ok(options);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AddPassKeyOptions Error for UserId={UserId}", userId.Value);
            return BadRequest(new ErrorResponse { Error = "bad_request", Message = ex.Message });
        }
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpPost("passkey/add")]
    public async Task<IActionResult> AddPassKey([FromBody] AuthenticatorAttestationRawResponse response, [FromQuery] string? name = null)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        try
        {
            if (!_cache.TryGetValue($"add_passkey_options_{userId.Value}", out CredentialCreateOptions? options) || options == null)
            {
                return BadRequest(new ErrorResponse
                {
                    Error = "expired",
                    Message = "Passkey registration options not found or expired. Please try again."
                });
            }

            var passKey = await _passKeyService.AddPassKeyAsync(userId.Value, response, options, name);
            _cache.Remove($"add_passkey_options_{userId.Value}");

            _logger.LogInformation("AddPassKey: Added PassKeyId={PassKeyId} for UserId={UserId}", passKey.Id, userId.Value);
            return Ok(passKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AddPassKey Error for UserId={UserId}", userId.Value);
            return BadRequest(new ErrorResponse { Error = "bad_request", Message = ex.Message });
        }
    }

    [Authorize(AuthenticationSchemes = WebOrApiAuthSchemes)]
    [HttpDelete("passkeys/{id:guid}")]
    public async Task<IActionResult> DeletePassKey(Guid id)
    {
        var userId = GetCurrentUserId();
        if (userId == null) return Unauthorized();

        var result = await _passKeyService.DeletePassKeyAsync(userId.Value, id);
        return result switch
        {
            DeletePassKeyResult.Deleted => NoContent(),
            DeletePassKeyResult.NotFound => NotFound(),
            DeletePassKeyResult.LastPassKeyNotAllowed => BadRequest(new ErrorResponse
            {
                Error = "last_passkey",
                Message = "You cannot remove your only passkey. Add another passkey first."
            }),
            _ => BadRequest()
        };
    }

    private Guid? GetCurrentUserId()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(userIdStr, out var userId) ? userId : null;
    }

    private Task SignInCookieAsync(User user)
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Name, user.DisplayName)
        };

        var claimsIdentity = new ClaimsIdentity(claims, "Cookies");
        return HttpContext.SignInAsync("Cookies", new ClaimsPrincipal(claimsIdentity), new AuthenticationProperties
        {
            IsPersistent = true,
            ExpiresUtc = DateTime.UtcNow.AddDays(14)
        });
    }

    [HttpPost("device-login-init")]
    public IActionResult DeviceLoginInit([FromBody] DeviceLoginInitRequest request)
    {
        _logger.LogInformation("DeviceLoginInit: Code={Code}", request.Code);
        _deviceCodeService.Initiate(request.Code);
        return Ok();
    }

    [AllowAnonymous]
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshTokenRequest request)
    {
        var refreshed = await _refreshTokenService.RefreshAsync(request.RefreshToken);
        if (refreshed == null)
        {
            _logger.LogWarning("Refresh: Invalid, expired, or revoked refresh token");
            return Unauthorized(new ErrorResponse
            {
                Error = "invalid_token",
                Message = "Refresh token is invalid, expired, or revoked. Please run 'watr login'."
            });
        }

        return Ok(refreshed);
    }

    [AllowAnonymous]
    [HttpPost("revoke")]
    public async Task<IActionResult> Revoke([FromBody] RevokeTokenRequest request)
    {
        var revoked = await _refreshTokenService.RevokeAsync(request.RefreshToken);
        _logger.LogInformation("Revoke: TokenRevoked={Revoked}", revoked);
        return Ok();
    }

    [HttpGet("device-login-status")]
    public IActionResult DeviceLoginStatus([FromQuery] string code)
    {
        var request = _deviceCodeService.GetRequest(code);
        if (request == null)
        {
            return NotFound("Device login request not found or expired");
        }

        if (request.Status == DeviceCodeStatus.Approved)
        {
            _logger.LogInformation("DeviceLoginStatus: Approved for Code={Code}", code);
            return Ok(new
            {
                status = "approved",
                accessToken = request.AccessToken,
                refreshToken = request.RefreshToken
            });
        }

        return Ok(new { status = "pending" });
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        _logger.LogInformation("Logout (POST): User={User}", User.FindFirstValue(ClaimTypes.NameIdentifier));
        await HttpContext.SignOutAsync("Cookies");
        return Ok();
    }

    [HttpGet("logout")]
    public async Task<IActionResult> LogoutGet()
    {
        _logger.LogInformation("Logout (GET): User={User}", User.FindFirstValue(ClaimTypes.NameIdentifier));
        await HttpContext.SignOutAsync("Cookies");
        return Redirect("/login");
    }
}

public class DeviceLoginInitRequest
{
    public string Code { get; set; } = string.Empty;
}
