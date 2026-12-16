using System.Net;
using System.Net.Http.Json;

namespace Rct.Api.Services;

/// <summary>Die Server-zu-Server-Aufrufe an RookHub (dort <c>RctConnectController</c>). Jede Antwort, die RookHub
/// nicht eindeutig gibt (nicht erreichbar, 429, 5xx, falsches Geheimnis), ist „unbekannt" — nie „kein Recht".</summary>
public class RookHubClient(HttpClient http, IConfiguration config, ILogger<RookHubClient> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    public sealed record Identity(int UserId, string Username);
    private sealed record Access(bool Allowed);

    public enum ExchangeOutcome { Ok, Rejected, Unavailable }

    private readonly RookHubOptions? _options = RookHubOptions.Load(config);

    public async Task<(ExchangeOutcome Outcome, Identity? Identity)> ExchangeAsync(string code, string verifier, CancellationToken ct)
    {
        try
        {
            using var res = await PostAsync("exchange", new { code, verifier }, ct);
            if (res.StatusCode == HttpStatusCode.BadRequest) return (ExchangeOutcome.Rejected, null);
            if (res.IsSuccessStatusCode
                && await res.Content.ReadFromJsonAsync<Identity>(ct) is { UserId: > 0, Username.Length: > 0 } id)
                return (ExchangeOutcome.Ok, id);
            logger.LogError("RookHub: code exchange answered {Status}", (int)res.StatusCode);
        }
        catch (Exception ex) when (IsTransport(ex, ct))
        {
            logger.LogWarning("RookHub: code exchange failed ({Error})", ex.GetType().Name);
        }
        return (ExchangeOutcome.Unavailable, null);
    }

    /// <summary>Besteht das Recht noch? <c>null</c> = RookHub hat keine klare Antwort gegeben.</summary>
    public async Task<bool?> IsAllowedAsync(int rookHubUserId, CancellationToken ct)
    {
        try
        {
            using var res = await PostAsync("access", new { userId = rookHubUserId }, ct);
            if (res.StatusCode == HttpStatusCode.OK) return (await res.Content.ReadFromJsonAsync<Access>(ct))?.Allowed;
            logger.LogError("RookHub: access check answered {Status}", (int)res.StatusCode);
        }
        catch (Exception ex) when (IsTransport(ex, ct))
        {
            logger.LogWarning("RookHub: access check failed ({Error})", ex.GetType().Name);
        }
        return null;
    }

    public sealed record TrainingEntry(int UserId, DateOnly Day, int Seconds);
    private sealed record TrainingResult(List<int>? IgnoredUsers);

    /// <summary>Rechenzeit als Tagessummen melden. Rückgabe: Konten, die RookHub nicht übernommen hat; <c>null</c> = nichts
    /// übernommen (nicht erreichbar, falsches Geheimnis, Schnittstelle noch nicht da).</summary>
    public async Task<IReadOnlyCollection<int>?> SendTrainingAsync(IReadOnlyCollection<TrainingEntry> days, CancellationToken ct)
    {
        try
        {
            using var res = await PostAsync("training", new { days }, ct);
            if (res.StatusCode == HttpStatusCode.OK && await res.Content.ReadFromJsonAsync<TrainingResult>(ct) is { } result)
                return result.IgnoredUsers ?? [];
            logger.LogWarning("RookHub: training time answered {Status}", (int)res.StatusCode);
        }
        catch (Exception ex) when (IsTransport(ex, ct))
        {
            logger.LogWarning("RookHub: training time not sent ({Error})", ex.GetType().Name);
        }
        return null;
    }

    private async Task<HttpResponseMessage> PostAsync(string path, object body, CancellationToken ct)
    {
        var options = _options ?? throw new InvalidOperationException("RookHub sign-in is not configured.");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{options.ApiUrl}/api/rct-connect/{path}")
        {
            Content = JsonContent.Create(body),
        };
        req.Headers.Add("X-Rct-Secret", options.SharedSecret);
        return await http.SendAsync(req, ct);
    }

    private static bool IsTransport(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException;
}
