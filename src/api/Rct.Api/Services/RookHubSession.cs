using System.Globalization;
using System.Security.Claims;

namespace Rct.Api.Services;

/// <summary>
/// Kennzeichen eines RCT-Tokens, das aus „Sign in with RookHub" stammt: an welches RookHub-Konto es gebunden ist und wann
/// sich der Nutzer dort zuletzt ausgewiesen hat. Es ist ein gewöhnliches RCT-JWT — von RookHub kommt kein Token.
/// </summary>
public sealed record RookHubSession(int RookHubUserId, DateTimeOffset SignedInAt)
{
    public const string IdClaim = "rh";
    public const string TimeClaim = "rhat";

    /// <summary>So lange gilt die RookHub-Anmeldung bei Konten ohne Passwort als Nachweis für heikle Änderungen.</summary>
    public static readonly TimeSpan ProofLifetime = TimeSpan.FromMinutes(10);

    public bool IsFresh => DateTimeOffset.UtcNow - SignedInAt < ProofLifetime;

    public static RookHubSession Start(int rookHubUserId) => new(rookHubUserId, DateTimeOffset.UtcNow);

    public static RookHubSession? From(ClaimsPrincipal? user) =>
        int.TryParse(user?.FindFirstValue(IdClaim), out var id)
        && long.TryParse(user?.FindFirstValue(TimeClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            ? new(id, DateTimeOffset.FromUnixTimeSeconds(at)) : null;

    public IEnumerable<Claim> ToClaims() =>
    [
        new(IdClaim, RookHubUserId.ToString(CultureInfo.InvariantCulture)),
        new(TimeClaim, SignedInAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
    ];
}
