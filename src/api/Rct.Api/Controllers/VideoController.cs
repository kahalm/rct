using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Net.Http.Headers;
using Rct.Api.DTOs;
using Rct.Api.Services;

namespace Rct.Api.Controllers;

/// <summary>
/// Review-Videos vom eigenen Server. Zwei Schritte: ein ANGEMELDETER Aufruf holt die befristete
/// Adresse (dieselbe Zugriffsprüfung wie bei der Stellung), das <c>&lt;video&gt;</c>-Element lädt
/// dann ohne Header darüber. Siehe <see cref="VideoService"/>.
/// </summary>
[ApiController]
public class VideoController : BaseApiController
{
    private readonly VideoService _videos;

    public VideoController(VideoService videos) => _videos = videos;

    /// <summary>Review-Video zum Kapitel dieser Stellung (ohne Kapitel: das Trial-Video).</summary>
    [HttpGet("api/calculations/positions/{bookPuzzleId}/video")]
    [Authorize]
    public async Task<ActionResult<ChapterVideoDto>> GetForPosition(int bookPuzzleId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";   // enthält eine befristete Adresse
        try { return Ok(await _videos.GetForPositionAsync(GetUserId(), bookPuzzleId, IsAdmin, ct)); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
    }

    /// <summary>Die Videodatei zu einer ausgestellten Adresse, mit Range (206) fürs Spulen.</summary>
    [HttpGet("api/videos/{token}")]
    [HttpHead("api/videos/{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> Stream(string token, CancellationToken ct)
    {
        var (allowed, path) = await _videos.ResolveAsync(token, ct);
        if (!allowed) return StatusCode(StatusCodes.Status403Forbidden);
        if (path == null) return NotFound();

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return NotFound(); }

        // Ein pausiertes Video liest nicht weiter — ohne das hier bricht Kestrel nach 5 s ab.
        if (HttpContext.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = null;
        Response.Headers.CacheControl = "private, no-store";
        // Auch ein vorgelagerter nginx soll die großen Dateien nicht auf Platte zwischenpuffern.
        Response.Headers["X-Accel-Buffering"] = "no";
        var modified = new DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(path));
        var etag = new EntityTagHeaderValue($"\"{modified.ToUnixTimeSeconds():x}-{stream.Length:x}\"");
        return File(stream, "video/mp4", modified, etag, enableRangeProcessing: true);
    }
}
