namespace Rct.Api.Services;

/// <summary>
/// Konfiguration für „Sign in with RookHub". Fehlt ein Wert (oder taugt er nicht), ist die Funktion aus: kein Knopf,
/// Endpunkte 404, kein Startfehler.
/// </summary>
/// <param name="BaseUrl">Öffentliche RookHub-Adresse; dorthin geht der BROWSER.</param>
/// <param name="ApiUrl">Adresse, unter der die RCT-API RookHub erreicht (Vorgabe: BaseUrl).</param>
/// <param name="SharedSecret">Gemeinsames Geheimnis, derselbe Wert wie Rct:SharedSecret in RookHub.</param>
public sealed record RookHubOptions(string BaseUrl, string ApiUrl, string SharedSecret)
{
    public const int MinSecretLength = 32;

    public static RookHubOptions? Load(IConfiguration config)
    {
        var secret = config["RookHub:SharedSecret"]?.Trim();
        if (string.IsNullOrEmpty(secret) || secret.Length < MinSecretLength
            || secret.StartsWith("change_me", StringComparison.OrdinalIgnoreCase)) return null;
        // Der Browser wird nur verschlüsselt losgeschickt (Ausnahme: lokaler Rechner). Die Server-Adresse darf im
        // eigenen Netz http sein.
        var baseUrl = Origin(config["RookHub:BaseUrl"], allowHttp: false);
        if (baseUrl == null) return null;
        var rawApi = config["RookHub:ApiUrl"];
        var apiUrl = string.IsNullOrWhiteSpace(rawApi) ? baseUrl : Origin(rawApi, allowHttp: true);
        return apiUrl == null ? null : new RookHubOptions(baseUrl, apiUrl, secret);
    }

    private static string? Origin(string? value, bool allowHttp)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps
            && !(uri.Scheme == Uri.UriSchemeHttp && (allowHttp || uri.IsLoopback))) return null;
        return uri.AbsolutePath == "/" && uri.Query == "" && uri.Fragment == "" && uri.UserInfo == ""
            ? uri.GetLeftPart(UriPartial.Authority) : null;
    }
}
