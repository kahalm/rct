using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Rct.Api.Data;
using Rct.Api.DTOs;
using Rct.Api.Models;

namespace Rct.Api.Services;

/// <summary>Fachlicher Fehler der RookHub-Anmeldung mit fertigem Text für den Nutzer.</summary>
public sealed class RookHubLoginException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// „Sign in with RookHub": anmelden, verbinden, trennen. Die Zuordnung hängt allein an der RookHub-Id
/// (<see cref="AppUser.RookHubUserId"/>) — NIE am gleichen Namen oder an der E-Mail, denn RookHub bestätigt E-Mails nicht.
/// </summary>
public class RookHubLoginService(
    AppDbContext db, AuthService auth, RookHubClient client, RookHubAccessService access, IMemoryCache cache,
    IEmailSender email, IConfiguration config, ILogger<RookHubLoginService> logger)
{
    public bool Enabled => access.Enabled;

    public string AuthorizeUrl(RookHubFlow flow) =>
        $"{access.Options!.BaseUrl}/connect/rct?state={flow.State}&challenge={RookHubFlowCookie.Challenge(flow)}";

    /// <summary>Verbinden eröffnet einen dauerhaften Zugang, darum das Passwort: ein abgegriffenes Token allein reicht
    /// nicht (wie beim Ändern der E-Mail).</summary>
    public async Task EnsureMayLinkAsync(int userId, string? password)
    {
        var user = await ActiveUserAsync(userId);
        if (user.RookHubUserId != null)
            throw new RookHubLoginException(409, "alreadyLinked", "This account is already connected to a RookHub account.");
        if (!await AuthService.VerifyPasswordThrottledAsync(cache, user, password))
            throw new RookHubLoginException(401, "password", "Current password is incorrect.");
    }

    public async Task EnsureLinkedAsync(int userId)
    {
        if ((await ActiveUserAsync(userId)).RookHubUserId == null)
            throw new RookHubLoginException(409, "notLinked", "This account is not connected to a RookHub account.");
    }

    /// <summary>Löst den Code ein und führt den begonnenen Vorgang zu Ende.</summary>
    /// <param name="currentUserId">Im Browser angemeldetes RCT-Konto; bei Link/Confirm muss es das startende sein.</param>
    /// <returns>Neue Anmeldung; <c>null</c> beim Verbinden (die laufende Sitzung bleibt).</returns>
    public async Task<AuthResponseDto?> CompleteAsync(RookHubFlow flow, string code, int? currentUserId, CancellationToken ct)
    {
        if (flow.Mode != RookHubFlowMode.Login && (flow.UserId == null || flow.UserId != currentUserId))
            throw new RookHubLoginException(409, "otherAccount",
                "You are no longer signed in to the account that started this. Please sign in and try again.");

        var (outcome, identity) = await client.ExchangeAsync(code, flow.Verifier, ct);
        if (outcome == RookHubClient.ExchangeOutcome.Unavailable)
            throw new RookHubLoginException(503, "unavailable", "RookHub cannot be reached right now. Please try again later.");
        if (identity == null)
            throw new RookHubLoginException(400, "rejected", "RookHub did not accept this sign-in. Please try again.");

        AppUser user;
        var newlyLinked = false;
        switch (flow.Mode)
        {
            case RookHubFlowMode.Link:
                (user, newlyLinked) = await LinkAsync(flow.UserId!.Value, identity.UserId);
                break;
            case RookHubFlowMode.Confirm:
                user = await ActiveUserAsync(flow.UserId!.Value);
                if (user.RookHubUserId != identity.UserId)
                    throw new RookHubLoginException(409, "differentRookHub",
                        $"You are signed in to RookHub as \"{identity.Username}\", which is not the account connected here.");
                break;
            default:
                user = await FindOrCreateAsync(identity);
                break;
        }

        user.RookHubConfirmedAt = DateTime.UtcNow;
        user.RookHubUsername = DisplayName(identity.Username);
        await db.SaveChangesAsync(CancellationToken.None);
        access.Remember(identity.UserId);
        AuthUserValidation.Invalidate(cache, user.Id);
        logger.LogInformation("RookHub sign-in: {Mode} for user {UserId}", flow.Mode, user.Id);
        if (newlyLinked) NotifyLinked(user);
        return flow.Mode == RookHubFlowMode.Link ? null : auth.IssueToken(user, RookHubSession.Start(identity.UserId));
    }

    /// <summary>Bindung lösen. Nur mit Passwort, sonst käme niemand mehr in das Konto. Sitzungen aus der
    /// RookHub-Anmeldung enden damit.</summary>
    public async Task UnlinkAsync(int userId)
    {
        var user = await ActiveUserAsync(userId);
        if (user.RookHubUserId == null) return;
        if (!user.HasPassword)
            throw new RookHubLoginException(409, "noPassword", "Set a password first. Without one you could no longer sign in to this account.");
        user.DisconnectRookHub();
        await db.SaveChangesAsync();
        AuthUserValidation.Invalidate(cache, userId);
        logger.LogInformation("RookHub sign-in: user {UserId} disconnected", userId);
    }

    private async Task<AppUser> ActiveUserAsync(int userId) =>
        await db.AppUsers.FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null)
        ?? throw new RookHubLoginException(404, "notFound", "User not found.");

    private async Task<(AppUser User, bool New)> LinkAsync(int userId, int rookHubUserId)
    {
        var user = await ActiveUserAsync(userId);
        if (user.RookHubUserId == rookHubUserId) return (user, false);
        if (user.RookHubUserId != null)
            throw new RookHubLoginException(409, "alreadyLinked", "This account is already connected to a RookHub account.");
        var other = await db.AppUsers.FirstOrDefaultAsync(u => u.RookHubUserId == rookHubUserId);
        if (other != null) throw Taken(other.Username);
        user.RookHubUserId = rookHubUserId;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (AuthService.IsUniqueViolation(ex))
        {
            throw Taken(null);
        }
        return (user, true);
    }

    /// <summary>Nur zum Anzeigen: ohne Steuerzeichen und höchstens so lang wie die Spalte.</summary>
    private static string? DisplayName(string name)
    {
        var clean = string.Concat(name.Where(c => !char.IsControl(c))).Trim();
        if (clean.Length > AppUser.MaxRookHubUsername) clean = clean[..AppUser.MaxRookHubUsername];
        return clean.Length > 0 ? clean : null;
    }

    /// <summary>Dem Besitzer melden, dass es jetzt einen weiteren Weg in sein Konto gibt. Läuft nebenher: ein langsamer oder
    /// gestörter Mailserver hält das Verbinden nicht auf. Ohne Mailversand oder eigene Adresse geschieht nichts.</summary>
    private void NotifyLinked(AppUser user)
    {
        if (!email.IsEnabled || user.RealEmail is not { } to) return;
        var (id, mail) = (user.Id, BuildLinkedMail(user.Username, user.RookHubUsername, config["App:BaseUrl"]?.TrimEnd('/')));
        _ = Task.Run(async () =>
        {
            try { await email.SendAsync(to, mail.Subject, mail.Html, mail.Text); }
            catch (Exception ex) { logger.LogError(ex, "RookHub sign-in: mail about the new connection failed for user {UserId}", id); }
        });
    }

    private static (string Subject, string Html, string Text) BuildLinkedMail(string username, string? rookHubUsername, string? baseUrl)
    {
        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        var account = rookHubUsername == null ? "a RookHub account" : $"the RookHub account \"{rookHubUsername}\"";
        var what = $"your Real Chess Training account was just connected to {account}. You can now sign in here with it.";
        const string ok = "If this was you, there is nothing to do.";
        const string notYou = "If this was not you, set a new password and tick \"Disconnect this RookHub account\" there";
        var link = string.IsNullOrEmpty(baseUrl) ? null : $"{baseUrl}/forgot-password";
        var text = $"Hello {username},\n\n{what}\n\n{ok}\n{notYou}{(link == null ? "." : $":\n{link}")}\n\n— Real Chess Training";
        var html = PasswordResetService.MailHeader(baseUrl) +
            $"<p>Hello {E(username)},</p><p>{E(what)}</p><p>{ok}<br>{E(notYou)}{(link == null ? "." : $": <a href=\"{E(link)}\">{E(link)}</a>")}</p>" +
            "<p>— Real Chess Training</p>";
        return ("Real Chess Training — RookHub account connected", html, text);
    }

    private static RookHubLoginException Taken(string? username) => new(409, "taken",
        "This RookHub account is already connected to "
        + (username == null ? "another Real Chess Training account" : $"the Real Chess Training account \"{username}\"")
        + ". Sign in with RookHub and delete that account in its profile (or disconnect it there), then try again.");

    private async Task<AppUser> FindOrCreateAsync(RookHubClient.Identity identity)
    {
        for (var attempt = 0; ; attempt++)
        {
            var existing = await db.AppUsers.FirstOrDefaultAsync(u => u.RookHubUserId == identity.UserId && u.DeletedAt == null);
            if (existing != null) return existing;
            var user = new AppUser
            {
                Username = await FreeUsernameAsync(identity),
                // Pflicht und eindeutig; an diese reservierte Adresse wird nie geschrieben, und sie wird nirgends gezeigt.
                Email = $"rookhub-{identity.UserId}{AppUser.PlaceholderEmailDomain}",
                PasswordHash = "",
                SecurityStamp = AuthService.NewSecurityStamp(),
                RookHubUserId = identity.UserId,
            };
            db.AppUsers.Add(user);
            try
            {
                await db.SaveChangesAsync();
                return user;
            }
            catch (DbUpdateException ex) when (attempt < 3 && AuthService.IsUniqueViolation(ex))
            {
                // Doppelklick oder gleichzeitig vergebener Name: neu nachsehen.
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<string> FreeUsernameAsync(RookHubClient.Identity identity)
    {
        // '@' ersetzen: die Anmeldung nimmt Name ODER E-Mail, ein Name darf keiner fremden Adresse gleichen.
        var name = identity.Username.Trim().Replace('@', '_');
        if (name.Length > 50) name = name[..50].TrimEnd();
        if (name.Length < 3 || AuthService.IsReservedIdentity(name, null)) name = $"rookhub-{identity.UserId}";
        for (var i = 1; i <= 50; i++)
        {
            var suffix = i == 1 ? "" : "-" + i;
            var candidate = (name.Length + suffix.Length > 50 ? name[..(50 - suffix.Length)] : name) + suffix;
            var lower = candidate.ToLower();
            if (!await db.AppUsers.AnyAsync(u => u.Username.ToLower() == lower)) return candidate;
        }
        return "rookhub-" + Guid.NewGuid().ToString("N")[..12];
    }
}
