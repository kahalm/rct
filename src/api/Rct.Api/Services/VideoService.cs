using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Rct.Api.Data;
using Rct.Api.DTOs;

namespace Rct.Api.Services;

/// <summary>
/// Stellt befristete Adressen für Review-Videos aus und löst sie wieder auf. Nötig, weil ein
/// <c>&lt;video&gt;</c>-Element keinen Authorization-Header mitschicken kann.
///
/// <para>Aufbau: <c>userId.positionId.ablauf.bindung.signatur</c>. Die Bindung ist ein Hash über
/// Video-Id und Security-Stamp: die Adresse gilt nur für genau dieses eine Video, verfällt beim
/// Passwortwechsel und verrät die YouTube-Id nicht. Es ist KEIN JWT und mit einem eigenen,
/// abgeleiteten Schlüssel signiert — als Login-Token taugt sie nirgends. Der Schlüssel hängt nur
/// an <c>Jwt:Key</c>, ein Neustart macht laufende Adressen also nicht ungültig.</para>
/// </summary>
public class VideoService
{
    /// <summary>Gültigkeit: ein 50-Minuten-Video samt langer Pausen läuft durch.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(6);

    /// <summary>Ergebnis der Zugriffsprüfung je Adresse kurz merken (Spulen = viele Anfragen);
    /// so lange wie beim Login-Token wirkt ein Entzug also verzögert.</summary>
    private static readonly TimeSpan CheckTtl = AuthUserValidation.CacheTtl;

    private readonly AppDbContext _db;
    private readonly CalculationService _calculations;
    private readonly VideoLibrary _library;
    private readonly IMemoryCache _cache;
    private readonly byte[] _key;

    public VideoService(AppDbContext db, CalculationService calculations, VideoLibrary library,
        IMemoryCache cache, IConfiguration config)
    {
        _db = db;
        _calculations = calculations;
        _library = library;
        _cache = cache;
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256,
            Encoding.UTF8.GetBytes(config["Jwt:Key"] ?? throw new InvalidOperationException("JWT key not configured")),
            32, info: "rct-video-link-v1"u8.ToArray());
    }

    /// <summary>Stand des Review-Videos zum Kapitel dieser Stellung, samt frischer Adresse, wenn
    /// die Datei da ist.</summary>
    /// <exception cref="KeyNotFoundException">Stellung unbekannt oder für den User nicht sichtbar.</exception>
    public async Task<ChapterVideoDto> GetForPositionAsync(int userId, int positionId, bool isAdmin,
        CancellationToken ct = default)
    {
        var videoUrl = await _calculations.GetReviewVideoUrlAsync(userId, positionId, isAdmin, ct);
        if (videoUrl == null) return new ChapterVideoDto { Status = ChapterVideoStatus.None };

        var videoId = VideoLibrary.ExtractId(videoUrl);
        if (videoId == null || !_library.IsAvailable)
            return new ChapterVideoDto { Status = ChapterVideoStatus.Unavailable };
        if (_library.Find(videoId) == null)
            return new ChapterVideoDto { Status = ChapterVideoStatus.Preparing };

        var stamp = await _db.AppUsers.Where(u => u.Id == userId)
            .Select(u => u.SecurityStamp).FirstOrDefaultAsync(ct);
        var expires = DateTimeOffset.UtcNow.Add(LinkLifetime);
        var payload = string.Create(CultureInfo.InvariantCulture,
            $"{userId}.{positionId}.{expires.ToUnixTimeSeconds()}.{Binding(videoId, stamp)}");
        return new ChapterVideoDto
        {
            Status = ChapterVideoStatus.Ready,
            Url = $"/api/videos/{payload}.{Sign("link", payload)}",
            ExpiresAt = expires.UtcDateTime,
        };
    }

    /// <summary>Datei zu einer ausgestellten Adresse. <c>Allowed=false</c> = gefälscht, abgelaufen
    /// oder Zugriff inzwischen weg; <c>Path=null</c> bei erlaubter Adresse = Datei verschwunden.</summary>
    public async Task<(bool Allowed, string? Path)> ResolveAsync(string token, CancellationToken ct = default)
    {
        // Signatur und Ablauf ZUERST: Unsinn kostet so keine Datenbankabfrage.
        var cut = token.LastIndexOf('.');
        if (cut < 0) return (false, null);
        var payload = token[..cut];
        if (!SameText(token[(cut + 1)..], Sign("link", payload))) return (false, null);
        var parts = payload.Split('.');
        if (parts.Length != 4
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var userId)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var positionId)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var expires)
            || expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return (false, null);

        var cacheKey = "video-link:" + token;
        if (!_cache.TryGetValue(cacheKey, out string? videoId))
        {
            videoId = await CheckAccessAsync(userId, positionId, parts[3], ct);
            _cache.Set(cacheKey, videoId, CheckTtl);
        }
        return videoId == null ? (false, null) : (true, _library.Find(videoId));
    }

    /// <summary>Dieselben Regeln wie beim Ausstellen, mit dem HEUTIGEN Stand: Konto aktiv, Kapitel
    /// sichtbar, Video unverändert.</summary>
    private async Task<string?> CheckAccessAsync(int userId, int positionId, string binding, CancellationToken ct)
    {
        var user = await _db.AppUsers.Where(u => u.Id == userId && u.DeletedAt == null)
            .Select(u => new { u.IsAdmin, u.SecurityStamp }).FirstOrDefaultAsync(ct);
        if (user == null) return null;
        try
        {
            var videoId = VideoLibrary.ExtractId(
                await _calculations.GetReviewVideoUrlAsync(userId, positionId, user.IsAdmin, ct));
            return videoId != null && SameText(binding, Binding(videoId, user.SecurityStamp)) ? videoId : null;
        }
        catch (KeyNotFoundException) { return null; }
    }

    private string Binding(string videoId, string? stamp) => Sign("video", $"{videoId}.{stamp}");

    private string Sign(string purpose, string text)
        => WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{purpose}:{text}")));

    private static bool SameText(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
