using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Rct.Api.Tests;

/// <summary>RookHubs Seite der Meldung: prüft das Geheimnis, behält je Konto und Tag die höhere Summe.</summary>
public sealed class FakeRookHub : HttpMessageHandler
{
    public string Secret = TestDb.Secret;
    public bool Down;
    /// <summary>Speichert, aber die Antwort geht verloren.</summary>
    public bool LoseAnswer;
    public HashSet<int> Refuses = [];
    public readonly Dictionary<(int User, string Day), int> Stored = [];
    public readonly List<string> Bodies = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("down");
        if (!req.RequestUri!.AbsolutePath.EndsWith("/api/rct-connect/training")) return new(HttpStatusCode.NotFound);
        if (req.Headers.GetValues("X-Rct-Secret").Single() != Secret) return new(HttpStatusCode.Unauthorized);
        var body = await req.Content!.ReadAsStringAsync(ct);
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
