using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Rct.Api.Services;

public enum RookHubFlowMode
{
    /// <summary>Anmelden (legt beim ersten Mal ein Konto an).</summary>
    Login,
    /// <summary>Das angemeldete RCT-Konto mit einem RookHub-Konto verbinden.</summary>
    Link,
    /// <summary>Für Konten ohne Passwort: sich vor heiklen Änderungen erneut ausweisen.</summary>
    Confirm,
}

/// <summary>Ein begonnener Vorgang. <paramref name="UserId"/> = RCT-Konto, das ihn gestartet hat (nicht bei Login).</summary>
public sealed record RookHubFlow(RookHubFlowMode Mode, string State, string Verifier, int? UserId, string? ReturnUrl, DateTimeOffset ExpiresAt);

/// <summary>
/// Bindet einen Vorgang an DIESEN Browser: state und PKCE-Verifier liegen in einem signierten HttpOnly-Cookie. Wer einem
/// anderen eine fertige Rücksprungadresse unterschiebt, scheitert — dort fehlt das Cookie (Schutz gegen Login-CSRF). Ein
/// Cookie statt sessionStorage, weil der Weg in der Android-App über einen anderen Tab zurückkommen kann. Das Präfix
/// <c>__Host-</c> verhindert, dass eine Nachbar-Subdomain es setzt.
/// </summary>
public sealed class RookHubFlowCookie
{
    public const string Name = "__Host-rct-rookhub";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly byte[] _key;

    public RookHubFlowCookie(IConfiguration config) =>
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256,
            Encoding.UTF8.GetBytes(config["Jwt:Key"] ?? throw new InvalidOperationException("JWT key not configured")),
            32, info: "rct-rookhub-flow-v1"u8.ToArray());

    public static RookHubFlow New(RookHubFlowMode mode, int? userId, string? returnUrl) =>
        new(mode, Random(), Random(), userId, SafeReturnUrl(returnUrl), DateTimeOffset.UtcNow + Lifetime);

    public static string Challenge(RookHubFlow flow) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(flow.Verifier)));

    public void Write(HttpResponse response, RookHubFlow flow)
    {
        var payload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(flow));
        response.Cookies.Append(Name, payload + "." + Sign(payload), Options(Lifetime));
    }

    public static void Delete(HttpResponse response) => response.Cookies.Delete(Name, Options(null));

    public RookHubFlow? Read(HttpRequest request)
    {
        if (request.Cookies[Name] is not { Length: > 0 } raw) return null;
        var dot = raw.IndexOf('.');
        if (dot < 1 || !Equal(Sign(raw[..dot]), raw[(dot + 1)..])) return null;
        try
        {
            var flow = JsonSerializer.Deserialize<RookHubFlow>(WebEncoders.Base64UrlDecode(raw[..dot]));
            return flow?.ExpiresAt > DateTimeOffset.UtcNow ? flow : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    public static bool Equal(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>Nur Wege innerhalb der App.</summary>
    private static string? SafeReturnUrl(string? url) =>
        url is { Length: > 0 and <= 300 } && url[0] == '/' && !url.StartsWith("//") && !url.Contains('\\')
        && !url.Any(char.IsControl) ? url : null;

    private string Sign(string payload) => WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payload)));

    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    // Secure immer: hinter nginx sieht die API nur http, Request.IsHttps wäre falsch.
    private static CookieOptions Options(TimeSpan? maxAge) => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = maxAge,
    };
}
