using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Rct.Api.Models;

/// <summary>Konto. Anders als RookHub ist die <see cref="Email"/> hier PFLICHT (non-null, eindeutig).</summary>
public class AppUser
{
    /// <summary>Reservierte Domäne für Konten ohne eigene Adresse: nie anschreiben, nie anzeigen.</summary>
    public const string PlaceholderEmailDomain = "@rct.invalid";

    public int Id { get; set; }

    [Required, MaxLength(50)]
    public string Username { get; set; } = string.Empty;

    /// <summary>E-Mail — PFLICHT bei RCT: eindeutig, wird bei der Registrierung normalisiert (lowercase).</summary>
    [Required, EmailAddress, MaxLength(255)]
    public string Email { get; set; } = string.Empty;

    /// <summary>Leer bei Konten, die nur über RookHub entstanden sind (<see cref="HasPassword"/>). Nie direkt an BCrypt
    /// geben, sondern über <c>AuthService.VerifyPassword</c>.</summary>
    [Required]
    public string PasswordHash { get; set; } = string.Empty;

    [NotMapped] public bool HasPassword => PasswordHash.Length > 0;

    /// <summary>E-Mail zum Anzeigen/Anschreiben; null bei der reservierten Platzhalteradresse.</summary>
    [NotMapped] public string? RealEmail => Email.EndsWith(PlaceholderEmailDomain, StringComparison.OrdinalIgnoreCase) ? null : Email;

    /// <summary>Verbundenes RookHub-Konto (dessen Id) — die EINZIGE Zuordnung, nie über Name oder E-Mail.</summary>
    public int? RookHubUserId { get; set; }

    /// <summary>Name dieses RookHub-Kontos bei der letzten Anmeldung oder Verbindung, NUR zum Anzeigen. Null, wenn er noch
    /// nicht bekannt ist (Verbindungen aus der Zeit davor).</summary>
    [MaxLength(MaxRookHubUsername)]
    public string? RookHubUsername { get; set; }

    public const int MaxRookHubUsername = 100;

    /// <summary>Verbindung lösen: alles, was an ihr hängt, geht gemeinsam.</summary>
    public void DisconnectRookHub()
    {
        RookHubUserId = null;
        RookHubUsername = null;
        RookHubConfirmedAt = null;
    }

    /// <summary>Wann RookHub das Recht auf RCT zuletzt bestätigt hat (UTC); null nach einem Nein. Trägt den Zugang
    /// begrenzt weiter, wenn RookHub nicht erreichbar ist (<c>RookHubAccessService</c>).</summary>
    public DateTime? RookHubConfirmedAt { get; set; }

    /// <summary>Rotiert bei Passwort-Änderung und invalidiert alte JWTs (sstamp-Claim). null = grandfathered.</summary>
    [MaxLength(64)]
    public string? SecurityStamp { get; set; }

    public bool IsAdmin { get; set; } = false;

    /// <summary>Kurs-Freischaltung: Die 6 kapitel-losen Trial-Stellungen sieht JEDER eingeloggte
    /// User; die Kurs-KAPITEL (Noel-Serie) sieht nur, wen der Admin freigeschaltet hat.
    /// Admins sehen immer alles.</summary>
    public bool CourseAccess { get; set; } = false;

    /// <summary>Tester sehen terminierte Kapitel schon ab deren <c>TesterReleaseAt</c>
    /// (<see cref="ChapterRelease"/>) — die Allgemeinheit erst ab <c>ReleaseAt</c>.</summary>
    public bool IsTester { get; set; } = false;

    /// <summary>Wurden diesem KONTO die Trial-Guidelines schon einmal gezeigt? Serverseitig,
    /// damit „einmalig" je User gilt — nicht je Geraet (localStorage war geraeteweit).</summary>
    public bool GuidelinesSeen { get; set; } = false;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Gesetzt bei Löschung/Anonymisierung — solche Konten können sich nicht mehr einloggen.</summary>
    public DateTime? DeletedAt { get; set; }
}
