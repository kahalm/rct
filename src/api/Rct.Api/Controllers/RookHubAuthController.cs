using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Rct.Api.DTOs;
using Rct.Api.Services;

namespace Rct.Api.Controllers;

/// <summary>„Sign in with RookHub" (siehe <see cref="RookHubLoginService"/>). Ohne Konfiguration antwortet alles außer dem
/// Stand mit 404.</summary>
[ApiController]
[Route("api/auth/rookhub")]
public class RookHubAuthController(RookHubLoginService service, RookHubFlowCookie cookie) : BaseApiController
{
    public const string RateLimitPolicy = "rookhub";

    [HttpGet("")]
    public ActionResult<RookHubStatusDto> Status() => Ok(new RookHubStatusDto { Enabled = service.Enabled });

    /// <summary>Anmeldung beginnen: merkt den Vorgang im Cookie und nennt die RookHub-Adresse.</summary>
    [HttpPost("start")]
    [EnableRateLimiting(RateLimitPolicy)]
    public ActionResult<RookHubRedirectDto> Start([FromBody] RookHubStartDto dto) =>
        service.Enabled ? Begin(RookHubFlowMode.Login, null, dto.ReturnUrl) : NotFound();

    [HttpPost("link/start")]
    [Authorize]
    [EnableRateLimiting("auth")]
    public Task<ActionResult<RookHubRedirectDto>> StartLink([FromBody] RookHubLinkStartDto dto) =>
        Guarded<RookHubRedirectDto>(async () =>
        {
            await service.EnsureMayLinkAsync(GetUserId(), dto.CurrentPassword);
            return Begin(RookHubFlowMode.Link, GetUserId(), "/profile");
        });

    [HttpPost("confirm/start")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy)]
    public Task<ActionResult<RookHubRedirectDto>> StartConfirm() =>
        Guarded<RookHubRedirectDto>(async () =>
        {
            await service.EnsureLinkedAsync(GetUserId());
            return Begin(RookHubFlowMode.Confirm, GetUserId(), "/profile");
        });

    /// <summary>Rückkehr von RookHub mit dem Einmal-Code. Das Cookie ist danach in jedem Fall verbraucht.</summary>
    [HttpPost("complete")]
    [EnableRateLimiting(RateLimitPolicy)]
    public Task<ActionResult<RookHubResultDto>> Complete([FromBody] RookHubCompleteDto dto, CancellationToken ct) =>
        Guarded<RookHubResultDto>(async () =>
        {
            var flow = cookie.Read(Request);
            if (flow == null || !RookHubFlowCookie.Equal(flow.State, dto.State))
                throw new RookHubLoginException(400, "expired",
                    "This sign-in has expired or was started in another browser. Please try again.");
            RookHubFlowCookie.Delete(Response);
            var auth = await service.CompleteAsync(flow, dto.Code, GetUserIdOrNull(), ct);
            return Ok(new RookHubResultDto { Auth = auth, ReturnUrl = flow.ReturnUrl });
        });

    [HttpDelete("link")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> Unlink()
    {
        // Lösen geht auch bei abgeschalteter Funktion.
        try { await service.UnlinkAsync(GetUserId()); return NoContent(); }
        catch (RookHubLoginException ex) { return Problem(ex); }
    }

    private ActionResult<RookHubRedirectDto> Begin(RookHubFlowMode mode, int? userId, string? returnUrl)
    {
        var flow = RookHubFlowCookie.New(mode, userId, returnUrl);
        cookie.Write(Response, flow);
        return Ok(new RookHubRedirectDto { Url = service.AuthorizeUrl(flow) });
    }

    private async Task<ActionResult<T>> Guarded<T>(Func<Task<ActionResult<T>>> action)
    {
        if (!service.Enabled) return NotFound();
        Response.Headers.CacheControl = "no-store";
        try { return await action(); }
        catch (RookHubLoginException ex) { return Problem(ex); }
    }

    private ObjectResult Problem(RookHubLoginException ex) => StatusCode(ex.Status, new { message = ex.Message, code = ex.Code });
}
