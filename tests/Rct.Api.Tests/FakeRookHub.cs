using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Rct.Api.Tests;

/// <summary>RookHubs Seite: prüft das Geheimnis, löst Codes ein, kennt die Rechte und behält je Konto und Tag die höhere Summe.</summary>
public sealed class FakeRookHub : HttpMessageHandler
{
    public string Secret = TestDb.Secret;
    public bool Down;
    /// <summary>Speichert, aber die Antwort geht verloren.</summary>
    public bool LoseAnswer;
    public HashSet<int> Refuses = [];
    /// <summary>Konten mit dem Recht auf RCT; null = die Frage wird nicht beantwortet (404).</summary>
    public HashSet<int>? Allowed;
    /// <summary>Einmal-Codes einer Anmeldung.</summary>
    public readonly Dictionary<string, (int UserId, string Username)> Codes = [];
    public readonly Dictionary<(int User, string Day), int> Stored = [];
    public readonly List<string> Bodies = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("down");
        var path = req.RequestUri!.AbsolutePath;
        if (!path.StartsWith("/api/rct-connect/")) return new(HttpStatusCode.NotFound);
        if (req.Headers.GetValues("X-Rct-Secret").Single() != Secret) return new(HttpStatusCode.Unauthorized);
        var body = await req.Content!.ReadAsStringAsync(ct);
        if (path.EndsWith("/access") && Allowed != null)
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { allowed = Allowed.Contains(JsonDocument.Parse(body).RootElement.GetProperty("userId").GetInt32()) }) };
        if (path.EndsWith("/exchange"))
            return Codes.Remove(JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!, out var who)
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { userId = who.UserId, username = who.Username }) }
                : new(HttpStatusCode.BadRequest);
        if (!path.EndsWith("/training")) return new(HttpStatusCode.NotFound);
        Bodies.Add(body);
        var ignored = new HashSet<int>();
        foreach (var d in JsonDocument.Parse(body).RootElement.GetProperty("days").EnumerateArray())
        {
            var key = (d.GetProperty("userId").GetInt32(), d.GetProperty("day").GetString()!);
            if (Refuses.Contains(key.Item1)) { ignored.Add(key.Item1); continue; }
            Stored[key] = Math.Max(Stored.GetValueOrDefault(key), d.GetProperty("seconds").GetInt32());
        }
        if (LoseAnswer) throw new TaskCanceledException("timeout");
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ignoredUsers = ignored }) };
    }
}
