using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Rct.Api.Data;
using Rct.Api.DTOs;
using Rct.Api.Models;

namespace Rct.Api.Services;

/// <summary>
/// Schlankes Profil fuer RCT: eigenes Profil lesen/aendern (Username/E-Mail) und Konto loeschen
/// (DSGVO-Anonymisierung). Getrimmt gegenueber RookHub: kein UserProfile (FIDE/Discord/…),
/// keine API-Tokens, keine geteilten Inhalte — RCT kennt nur AppUser + CalculationTrees.
/// </summary>
public class ProfileService
{

    private readonly AppDbContext _db;
    private readonly ILogger<ProfileService> _logger;
    private readonly IMemoryCache _cache;

    public ProfileService(AppDbContext db, ILogger<ProfileService> logger, IMemoryCache cache)
    {
        _db = db;
        _logger = logger;
        _cache = cache;
    }

    /// <summary>Eigenes Profil. <paramref name="session"/>: Sitzung aus „Sign in with RookHub", sonst null.</summary>
    /// <exception cref="KeyNotFoundException">User existiert nicht.</exception>
    public async Task<ProfileDto> GetAsync(int userId, RookHubSession? session = null)
    {
        var user = await _db.AppUsers.FindAsync(userId)
            ?? throw new KeyNotFoundException("User not found.");
        // Anonymisierte Konten sind fuer die Profil-API nicht mehr existent (Restlaufzeit des
        // Auth-Caches darf kein Fenster oeffnen, Review-Finding).
        if (user.DeletedAt != null) throw new KeyNotFoundException("User not found.");
        return MapToDto(user, session);
    }

    /// <summary>
    /// Aendert Username und/oder E-Mail. Nur GESETZTE Felder werden geaendert (null = unveraendert).
    /// WICHTIG: bewusst KEINE Security-Stamp-Rotation — es aendert sich nur der Login-Name, das
    /// bestehende Token bleibt gueltig (wie RookHub).
    /// </summary>
    /// <exception cref="KeyNotFoundException">User existiert nicht.</exception>
    /// <exception cref="InvalidOperationException">Validierungs-/Duplikat-Fehler (Controller → 409).</exception>
    /// <exception cref="UnauthorizedAccessException">E-Mail-Aenderung ohne korrektes Passwort (Controller → 401).</exception>
    public async Task<ProfileDto> UpdateAsync(int userId, UpdateProfileDto dto, RookHubSession? session = null)
    {
        var user = await _db.AppUsers.FindAsync(userId)
            ?? throw new KeyNotFoundException("User not found.");
        // Geloeschte Konten sind unveraenderbar — sonst koennte im Auth-Cache-Restfenster wieder
        // Klartext-Identitaet in die anonymisierte Zeile geschrieben werden (Review-Finding).
        if (user.DeletedAt != null) throw new KeyNotFoundException("User not found.");

        if (dto.Username != null)
        {
            var username = dto.Username.Trim();
            if (username.Length < 3 || username.Length > 50)
                throw new InvalidOperationException("Username must be between 3 and 50 characters.");
            if (AuthService.IsReservedIdentity(username, null))
                throw new InvalidOperationException("This username is reserved.");
            // Den unveraenderten Namen schickt das Formular immer mit: ein aelteres Konto, dessen Name einer fremden
            // Adresse gleicht, soll trotzdem speichern koennen.
            if (username != user.Username && await AuthService.IsUsernameTakenAsync(_db, username, userId))
                throw new InvalidOperationException("Username is already taken.");
            user.Username = username;
        }

        if (dto.Email != null)
        {
            // E-Mail ist bei RCT PFLICHT (non-null, unique) — leere Eingabe kann nicht uebernommen werden.
            var email = dto.Email.Trim().ToLowerInvariant();
            if (email.Length == 0)
                throw new InvalidOperationException("Email is required.");
            if (!string.Equals(email, user.Email, StringComparison.Ordinal))
            {
                // Die E-Mail ist der Recovery-Kanal (Passwort-Reset): ein gestohlenes Token allein
                // darf sie NICHT umbiegen koennen (sonst Token → Mail wechseln → Reset → Uebernahme,
                // Review-Finding). Darum Passwort-Bestaetigung wie bei Passwortwechsel/Loeschung.
                if (!await AuthService.HasProofAsync(_cache, user, dto.CurrentPassword, session))
                    throw new UnauthorizedAccessException("Current password is required to change the email address.");
                if (AuthService.IsReservedIdentity(null, email))
                    throw new InvalidOperationException("This email is reserved.");
                if (await AuthService.IsEmailTakenAsync(_db, email, userId))
                    throw new InvalidOperationException("Email is already in use.");
                user.Email = email;
                // Links, die noch an die alte Adresse gingen, gelten nicht mehr.
                await PasswordResetService.RevokeOpenLinksAsync(_db, userId);
            }
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (AuthService.IsUniqueViolation(ex))
        {
            // Race am Unique-Index (paralleles Rename/Registrieren zwischen Vorabpruefung und
            // Save) → sauberer 409 statt unbehandeltem 500 (Review-Finding; Muster wie Register).
            throw new InvalidOperationException("Username or email already exists.");
        }
        return MapToDto(user, session);
    }

    /// <summary>Markiert die Trial-Guidelines fuer dieses Konto als gesehen (idempotent) —
    /// das Einmal-Popup gilt je USER, nicht je Geraet.</summary>
    public async Task MarkGuidelinesSeenAsync(int userId)
    {
        await _db.AppUsers.Where(u => u.Id == userId && !u.GuidelinesSeen)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.GuidelinesSeen, true));
    }

    /// <summary>
    /// Loescht das Konto DSGVO-konform: persoenliche Analysen (CalculationTrees) und offene
    /// Reset-Tokens werden entfernt, die Identitaet in-place anonymisiert (Unique-Spalten bekommen
    /// kollisionfreie Platzhalter), das Passwort unbrauchbar gemacht und der Security-Stamp rotiert
    /// (invalidiert alle bestehenden JWTs). Idempotent: ein bereits geloeschtes Konto ist ein No-op.
    /// </summary>
    /// <exception cref="KeyNotFoundException">User existiert nicht.</exception>
    /// <exception cref="UnauthorizedAccessException">Passwort falsch.</exception>
    public async Task DeleteAccountAsync(int userId, string? password, RookHubSession? session = null)
    {
        var user = await _db.AppUsers.FindAsync(userId)
            ?? throw new KeyNotFoundException("User not found.");

        if (user.DeletedAt != null)
            return; // bereits geloescht -> idempotent

        if (!await AuthService.HasProofAsync(_cache, user, password, session))
            throw new UnauthorizedAccessException("Password is incorrect.");

        await _db.InTransactionAsync(async () => { await AnonymizeAsync(userId); return true; }, lockUserId: userId);
        // Auth-Cache verwerfen: sonst validiert das alte Token trotz Rotation bis zu 60 s weiter
        // (und koennte im Restfenster die anonymisierte Zeile wieder befuellen, Review-Finding).
        AuthUserValidation.Invalidate(_cache, userId);
        _logger.LogInformation("AccountDeleted: user {UserId} anonymized.", userId);
    }

    /// <summary>Der schreibende Teil von <see cref="DeleteAccountAsync"/>, ganz oder gar nicht.</summary>
    private async Task AnonymizeAsync(int userId)
    {
        var user = await _db.AppUsers.SingleAsync(u => u.Id == userId);

        // Persoenliche Analysen (Kalkulations-Baeume) sind Nutzerinhalt → hart loeschen.
        // ExecuteDelete statt RemoveRange: die Baeume sind LONGTEXT — sie erst komplett in den
        // Speicher zu laden, nur um sie zu loeschen, ist unnoetig (Review-Finding).
        await _db.CalculationTrees.Where(t => t.UserId == userId).ExecuteDeleteAsync();
        await _db.TrainingDays.Where(d => d.UserId == userId).ExecuteDeleteAsync();
        // Offene Reset-Tokens duerfen ein geloeschtes Konto nicht wiederbeleben.
        await _db.PasswordResetTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync();

        // Identitaet anonymisieren (E-Mail ist NOT NULL + unique → deterministischer Platzhalter);
        // Zufallspasswort + Stamp-Rotation machen das Konto unbenutzbar und invalidieren alle JWTs.
        user.Username = $"deleted_user_{userId}";
        user.Email = $"deleted-{userId}@rct.invalid";
        AuthService.SetPassword(user, Guid.NewGuid().ToString());
        // Bindung an RookHub ist ein Personenbezug; danach kann sich dieses RookHub-Konto wieder neu anmelden.
        user.DisconnectRookHub();
        user.DeletedAt = DateTime.UtcNow;

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (AuthService.IsUniqueViolation(ex))
        {
            // Altbestand vor der Reservierungs-Sperre koennte die Platzhalter belegen — die
            // DSGVO-Loeschung darf daran NIE scheitern: eindeutige Zufalls-Suffixe als Ausweich.
            var salt = Guid.NewGuid().ToString("N")[..8];
            user.Username = $"deleted_user_{userId}_{salt}";
            user.Email = $"deleted-{userId}-{salt}@rct.invalid";
            await _db.SaveChangesAsync();
        }
    }

    private static ProfileDto MapToDto(AppUser user, RookHubSession? session) => new()
    {
        Username = user.Username,
        Email = user.RealEmail ?? string.Empty,
        HasPassword = user.HasPassword,
        RookHubLinked = user.RookHubUserId != null,
        RookHubUsername = user.RookHubUsername,
        ViaRookHub = session != null,
        RookHubFresh = session?.IsFresh ?? false,
        IsAdmin = user.IsAdmin,
        CreatedAt = user.CreatedAt,
    };
}
