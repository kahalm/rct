using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Rct.Api.Data;
using Rct.Api.Models;

namespace Rct.Api.Services;

/// <summary>
/// „Passwort vergessen"-Flow: Reset-Link per E-Mail anfordern (<see cref="RequestResetAsync"/>)
/// und neues Passwort mit dem Token aus der Mail setzen (<see cref="ResetPasswordAsync"/>).
///
/// Sicherheit:
/// - Der Roh-Token wird NIE gespeichert (nur SHA-256-Hex) und nur per Mail an die hinterlegte
///   Adresse geschickt → wer die Mail nicht hat, kann nicht zuruecksetzen.
/// - Tokens sind einmalig (<c>UsedAt</c>) und laufen nach <see cref="TokenTtl"/> ab.
/// - <see cref="RequestResetAsync"/> verraet NICHT, ob eine Adresse existiert (keine
///   User-Enumeration) — der Controller antwortet immer neutral mit 200.
/// </summary>
public class PasswordResetService
{
    public static readonly TimeSpan TokenTtl = TimeSpan.FromHours(1);

    /// <summary>Mindestabstand zwischen zwei Reset-Mails an DASSELBE Konto (Mail-Bombing-Schutz:
    /// der Per-IP-Limiter begrenzt Angreifer-Requests, nicht die Mails je OPFER).</summary>
    public static readonly TimeSpan RequestCooldown = TimeSpan.FromMinutes(3);
    private const int TokenBytes = 32;            // → ~43 Char Base64URL

    private readonly AppDbContext _db;
    private readonly IEmailSender _email;
    private readonly IConfiguration _config;
    private readonly ILogger<PasswordResetService> _logger;
    private readonly IMemoryCache _cache;

    public PasswordResetService(AppDbContext db, IEmailSender email, IConfiguration config,
        ILogger<PasswordResetService> logger, IMemoryCache cache)
    {
        _db = db;
        _email = email;
        _config = config;
        _logger = logger;
        _cache = cache;
    }

    /// <summary>
    /// Erzeugt — sofern die Adresse zu einem aktiven Konto gehoert — ein Reset-Token und
    /// schickt den Link per Mail. Gibt nie etwas ueber die Existenz der Adresse preis: bei
    /// unbekannter/fehlender Adresse passiert still nichts. Mail-Fehler werden geloggt, nicht
    /// nach aussen gereicht.
    /// </summary>
    public async Task RequestResetAsync(string email, CancellationToken ct = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var user = await _db.AppUsers
            .FirstOrDefaultAsync(u => u.Email == normalized && u.DeletedAt == null, ct);
        // Reservierte Platzhalteradresse (Konto nur ueber RookHub): dorthin geht nie eine Mail.
        if (user?.RealEmail == null)
        {
            _logger.LogInformation("PasswordReset: request for unknown/inactive email (no action)");
            return;
        }

        // SMTP aus (kein Email:SmtpHost): SendAsync waere ein stiller Drop — dann wuerden unten
        // trotzdem die noch gueltigen alten Links entwertet und faelschlich "dispatched" geloggt
        // (Review-Finding). Ohne Versandweg passiert hier deshalb GAR nichts.
        if (!_email.IsEnabled)
        {
            _logger.LogError("PasswordReset: email is not configured — request for user {UserId} ignored", user.Id);
            return;
        }

        // Cooldown je KONTO: wurde eben erst ein Token erzeugt, still nichts tun (neutrale
        // Antwort bleibt — kein Enumeration-Leak, aber Mail-Bombing je Opfer ist gedeckelt).
        var cooldownSince = DateTime.UtcNow - RequestCooldown;
        if (await _db.PasswordResetTokens.AnyAsync(t => t.UserId == user.Id && t.CreatedAt > cooldownSince, ct))
        {
            _logger.LogInformation("PasswordReset: cooldown active for user {UserId} (no mail)", user.Id);
            return;
        }

        // Gelegenheits-Purge: laengst abgelaufene Tokens loeschen — die Tabelle waechst sonst
        // unbegrenzt (Tokens werden nur entwertet, nie entfernt). 30 Tage Aufbewahrung reicht
        // fuer Diagnose; ExecuteDelete materialisiert nichts.
        var purgeBefore = DateTime.UtcNow - TimeSpan.FromDays(30);
        await _db.PasswordResetTokens.Where(t => t.ExpiresAt < purgeBefore).ExecuteDeleteAsync(ct);

        // ERST die Mail verschicken, DANN alte Tokens entwerten + das neue persistieren.
        // Umgekehrt (entwerten+committen vor dem Versand) liess ein SMTP-Ausfall den User mit
        // NULL funktionierenden Links zurueck: der bereits zugestellte alte Link war entwertet,
        // der neue kam nie an (Send-Fehler wird bewusst geschluckt, s. u.).
        var rawToken = GenerateRawToken();
        try
        {
            var link = BuildResetLink(rawToken);
            var (subject, html, text) = BuildEmail(user.Username, link, _config["App:BaseUrl"]?.TrimEnd('/'));
            await _email.SendAsync(user.Email, subject, html, text, ct);
        }
        catch (Exception ex)
        {
            // Nicht nach aussen reichen (Enumeration/UX) — aber sichtbar fuers Monitoring.
            // Nichts entwertet/persistiert → ein frueher zugestellter Link bleibt gueltig.
            _logger.LogError(ex, "PasswordReset: sending mail failed for user {UserId} — existing tokens kept", user.Id);
            return;
        }

        // Frueher angeforderte, noch offene Tokens des Users entwerten (nur das jeweils neueste gilt).
        var open = await _db.PasswordResetTokens
            .Where(t => t.UserId == user.Id && t.UsedAt == null)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var t in open) t.UsedAt = now;

        _db.PasswordResetTokens.Add(new PasswordResetToken
        {
            UserId = user.Id,
            TokenHash = ComputeHash(rawToken),
            CreatedAt = now,
            ExpiresAt = now.Add(TokenTtl),
        });
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("PasswordReset: token issued + mail dispatched for user {UserId}", user.Id);
    }

    /// <summary>
    /// Setzt das Passwort anhand eines gueltigen, nicht abgelaufenen, noch nicht verwendeten
    /// Tokens. Wirft <see cref="UnauthorizedAccessException"/>, wenn das Token ungueltig/abgelaufen
    /// /verbraucht ist oder der User nicht (mehr) aktiv ist.
    /// </summary>
    public async Task ResetPasswordAsync(string rawToken, string newPassword, CancellationToken ct = default)
    {
        var hash = ComputeHash(rawToken);
        var now = DateTime.UtcNow;
        var token = await _db.PasswordResetTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == hash, ct);

        if (token == null || token.UsedAt != null || token.ExpiresAt < now)
            throw new UnauthorizedAccessException("Invalid or expired reset token.");

        var user = token.User;
        if (user == null || user.DeletedAt != null)
            throw new UnauthorizedAccessException("Invalid or expired reset token.");

        // Neues Passwort + Stamp-Rotation → bestehende JWTs (alter sstamp-Claim) werden ungültig.
        AuthService.SetPassword(user, newPassword);
        token.UsedAt = now;

        // Alle weiteren offenen Tokens des Users ebenfalls entwerten.
        var others = await _db.PasswordResetTokens
            .Where(t => t.UserId == user.Id && t.UsedAt == null && t.Id != token.Id)
            .ToListAsync(ct);
        foreach (var t in others) t.UsedAt = now;

        await _db.SaveChangesAsync(ct);
        // Auth-Cache verwerfen: sonst bleibt (a) ein altes/gestohlenes Token bis zu 60 s gueltig
        // und (b) das nach dem Reset frisch erloggte Token wuerde gegen den gecachten alten Stamp
        // abgelehnt (Review-Finding).
        AuthUserValidation.Invalidate(_cache, user.Id);
        _logger.LogInformation("PasswordReset: password changed for user {UserId}", user.Id);
    }

    private string BuildResetLink(string rawToken)
    {
        // Ohne Basis-URL waere der Link relativ und in der Mail unklickbar — dann lieber GAR
        // keine Mail (Fehler landet via catch im Log) als eine kaputte (Review-Finding).
        var baseUrl = _config["App:BaseUrl"]?.TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
            throw new InvalidOperationException("App:BaseUrl is not configured — cannot build a reset link.");
        return $"{baseUrl}/reset-password?token={Uri.EscapeDataString(rawToken)}";
    }

    private static (string subject, string html, string text) BuildEmail(string username, string link, string? baseUrl)
    {
        var minutes = (int)TokenTtl.TotalMinutes;
        // Marken-Header (public/media/email-header.png, design/07): nur mit absoluter Basis-URL —
        // Mail-Clients laden Bilder ausschliesslich ueber absolute Adressen.
        var header = string.IsNullOrEmpty(baseUrl)
            ? string.Empty
            : $"<img src=\"{baseUrl}/media/email-header.png\" alt=\"Real Chess Training\" width=\"600\" " +
              "style=\"display:block;max-width:100%;height:auto;border-radius:8px;margin-bottom:12px\">";
        const string subject = "Real Chess Training — Passwort zurücksetzen";
        var text =
            $"Hallo {username},\n\n" +
            "für dein Real-Chess-Training-Konto wurde ein Zurücksetzen des Passworts angefordert.\n" +
            $"Öffne den folgenden Link, um ein neues Passwort zu setzen (gültig für {minutes} Minuten):\n\n" +
            $"{link}\n\n" +
            "Wenn du das nicht warst, kannst du diese E-Mail ignorieren — dein Passwort bleibt unverändert.\n\n" +
            "— Real Chess Training";
        var html =
            header +
            $"<p>Hallo {System.Net.WebUtility.HtmlEncode(username)},</p>" +
            "<p>für dein Real-Chess-Training-Konto wurde ein Zurücksetzen des Passworts angefordert. " +
            $"Klicke auf den folgenden Link, um ein neues Passwort zu setzen (gültig für {minutes} Minuten):</p>" +
            $"<p><a href=\"{System.Net.WebUtility.HtmlEncode(link)}\">Passwort jetzt zurücksetzen</a></p>" +
            $"<p style=\"color:#888;font-size:0.9em\">Falls der Link nicht funktioniert, kopiere diese Adresse in den Browser:<br>{System.Net.WebUtility.HtmlEncode(link)}</p>" +
            "<p>Wenn du das nicht warst, kannst du diese E-Mail ignorieren — dein Passwort bleibt unverändert.</p>" +
            "<p>— Real Chess Training</p>";
        return (subject, html, text);
    }

    private static string GenerateRawToken()
    {
        var buf = new byte[TokenBytes];
        RandomNumberGenerator.Fill(buf);
        return Convert.ToBase64String(buf)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    /// <summary>SHA-256-Hex (lowercase) eines Roh-Tokens.</summary>
    private static string ComputeHash(string rawToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
