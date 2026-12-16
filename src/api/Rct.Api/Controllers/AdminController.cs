using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Rct.Api.Data;
using Rct.Api.DTOs;
using Rct.Api.Services;

namespace Rct.Api.Controllers;

/// <summary>
/// User-Verwaltung (NUR Admin): alle registrierten Konten einsehen und die Kurs-Freischaltung
/// (<c>CourseAccess</c>) je Konto schalten. Die Freischaltung steuert ausschliesslich die
/// Sichtbarkeit der Kurs-KAPITEL — die Trial-Stellungen sieht jeder (CalculationService).
/// </summary>
[ApiController]
[Route("api/admin")]
[Authorize]
public class AdminController : BaseApiController
{
    private readonly AppDbContext _db;
    private readonly RookHubAccessService _rookHub;

    public AdminController(AppDbContext db, RookHubAccessService rookHub)
    {
        _db = db;
        _rookHub = rookHub;
    }

    /// <summary>Alle aktiven Konten (geloeschte/anonymisierte bleiben draussen), neueste zuerst.
    /// Filtern/Suchen macht der Client — bei der Zielgroesse dieses Portals bewusst ohne Paging.</summary>
    [HttpGet("users")]
    public async Task<ActionResult<List<AdminUserDto>>> GetUsers(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var users = await _db.AppUsers.AsNoTracking()
            .Where(u => u.DeletedAt == null)
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync(ct);
        return Ok(users.Select(ToDto));
    }

    /// <summary>Kurs-Freischaltung eines Kontos setzen/entziehen. Idempotent; wirkt sofort
    /// (kein Claim im JWT — der Server prueft die Freischaltung bei jedem Kurs-Zugriff).</summary>
    [HttpPut("users/{id}/course-access")]
    public async Task<ActionResult<AdminUserDto>> SetCourseAccess(int id, [FromBody] SetCourseAccessDto dto,
        CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var user = await _db.AppUsers.FirstOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct);
        if (user == null) return NotFound(new { message = "User not found." });

        user.CourseAccess = dto.Access;
        await _db.SaveChangesAsync(ct);
        return Ok(ToDto(user));
    }

    /// <summary>Tester-Status setzen/entziehen: Tester sehen terminierte Kapitel schon ab
    /// deren TesterReleaseAt. Idempotent, wirkt sofort.</summary>
    [HttpPut("users/{id}/tester")]
    public async Task<ActionResult<AdminUserDto>> SetTester(int id, [FromBody] SetTesterDto dto,
        CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var user = await _db.AppUsers.FirstOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct);
        if (user == null) return NotFound(new { message = "User not found." });

        user.IsTester = dto.Tester;
        await _db.SaveChangesAsync(ct);
        return Ok(ToDto(user));
    }

    private AdminUserDto ToDto(Rct.Api.Models.AppUser user) => new()
    {
        Id = user.Id,
        Username = user.Username,
        Email = user.RealEmail ?? string.Empty,
        IsAdmin = user.IsAdmin,
        CourseAccess = user.CourseAccess,
        RookHubLinked = user.RookHubUserId != null,
        RookHubCourseAccess = _rookHub.IsRecentlyConfirmed(user.RookHubConfirmedAt),
        IsTester = user.IsTester,
        CreatedAt = user.CreatedAt,
    };
}
