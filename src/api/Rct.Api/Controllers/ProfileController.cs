using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Rct.Api.DTOs;
using Rct.Api.Services;

namespace Rct.Api.Controllers;

[ApiController]
[Route("api/profile")]
[Authorize]
public class ProfileController : BaseApiController
{
    /// <summary>Für die Endpunkte, die ein Passwort prüfen (siehe Program.cs).</summary>
    public const string RateLimitPolicy = "profile";

    private readonly ProfileService _profileService;

    public ProfileController(ProfileService profileService)
    {
        _profileService = profileService;
    }

    [HttpGet("")]
    public async Task<ActionResult<ProfileDto>> Get()
    {
        return Ok(await _profileService.GetAsync(GetUserId(), RookHubSession.From(User)));
    }

    [HttpPut("")]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<ActionResult<ProfileDto>> Update([FromBody] UpdateProfileDto dto)
    {
        try
        {
            return Ok(await _profileService.UpdateAsync(GetUserId(), dto, RookHubSession.From(User)));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (UnauthorizedAccessException ex)
        {
            // E-Mail-Aenderung ohne korrektes Passwort (Besitznachweis fuer den Recovery-Kanal).
            return Unauthorized(new { message = ex.Message });
        }
        catch (RookHubLoginException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, code = ex.Code });
        }
    }

    /// <summary>Guidelines als gesehen markieren (Einmal-Popup je Konto; idempotent).</summary>
    [HttpPut("guidelines-seen")]
    public async Task<IActionResult> MarkGuidelinesSeen()
    {
        await _profileService.MarkGuidelinesSeenAsync(GetUserId());
        return NoContent();
    }

    /// <summary>Konto loeschen (DSGVO-Anonymisierung) — verlangt das aktuelle Passwort bzw. bei Konten
    /// ohne Passwort eine frische RookHub-Anmeldung.</summary>
    [HttpDelete("account")]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> DeleteAccount([FromBody] DeleteAccountDto dto)
    {
        try
        {
            await _profileService.DeleteAccountAsync(GetUserId(), dto.Password, RookHubSession.From(User));
            return NoContent();
        }
        catch (UnauthorizedAccessException ex)
        {
            return Unauthorized(new { message = ex.Message });
        }
        catch (RookHubLoginException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, code = ex.Code });
        }
    }
}
