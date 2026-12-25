using System.Text;

namespace Rct.Api.Services;

/// <summary>
/// Erkennt die Beispielwerte aus den öffentlichen Dateien dieses Repos (<c>.env.example</c>, <c>appsettings.Development.json</c>).
/// Mit dem Signaturschlüssel daraus könnte sich jeder Leser ein Admin-Token ausstellen.
/// </summary>
public static class PlaceholderSecrets
{
    private static readonly string[] Prefixes = ["change_me", "changeme", "your_", "dev-only-"];

    /// <summary>Leer ist kein Platzhalter; das entscheidet jede Stelle selbst.</summary>
    public static bool IsPlaceholder(string? value)
    {
        var v = value?.Trim() ?? "";
        return v.Length > 1 && v[0] == '<' && v[^1] == '>' || Prefixes.Any(p => v.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Der Signaturschlüssel, wenn er taugt; sonst startet die API nicht. Nur in der Entwicklungsumgebung darf es der
    /// mitgelieferte Beispielschlüssel sein.</summary>
    /// <exception cref="InvalidOperationException">Fehlt, zu kurz oder Platzhalter.</exception>
    public static string RequireJwtKey(IConfiguration config, IHostEnvironment env)
    {
        var key = config["Jwt:Key"] ?? throw new InvalidOperationException("JWT key not configured");
        if (Encoding.UTF8.GetByteCount(key) < 32)
            throw new InvalidOperationException("JWT key must be at least 32 bytes for HMAC-SHA256");
        if (IsPlaceholder(key) && !env.IsDevelopment())
            throw new InvalidOperationException(
                "Jwt:Key (JWT_KEY) is a placeholder from the public example files. Set a random value, e.g. openssl rand -base64 48.");
        return key;
    }
}
