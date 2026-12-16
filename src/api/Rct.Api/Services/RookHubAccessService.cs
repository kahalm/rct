using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Rct.Api.Data;

namespace Rct.Api.Services;

/// <summary>
/// Hat ein verbundenes RookHub-Konto (noch) das Recht auf RCT? Davon hängen Sitzungen aus „Sign in with RookHub" und der
/// abgeleitete Kurszugang ab. Nichts davon wird in <c>CourseAccess</c> geschrieben.
///
/// <list type="bullet">
/// <item>Antworten gelten <see cref="CacheTtl"/> — so lange wirkt ein Entzug höchstens verzögert (Videos: +1 min).</item>
/// <item>Gibt RookHub keine klare Antwort, zählt die letzte Bestätigung bis <see cref="Grace"/> weiter. Sie steht in der
/// Datenbank und übersteht damit auch einen Neustart von RCT. Nach einem klaren Nein gibt es keine Nachfrist.</item>
/// <item>Nach einem Fehlschlag wird <see cref="DownPause"/> lang nicht mehr gefragt, damit nicht jede Anfrage ins
/// Zeitlimit läuft.</item>
/// </list>
/// Gefragt wird nur für verbundene Konten; eigenständige RCT-Konten kommen hier nie vorbei.
/// </summary>
public sealed class RookHubAccessService(
    IServiceScopeFactory scopes, IMemoryCache cache, IConfiguration config, ILogger<RookHubAccessService> logger)
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DownPause = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Grace = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<int, Lazy<Task<bool>>> _running = new();
    private long _downUntilTicks;

    public RookHubOptions? Options { get; } = RookHubOptions.Load(config);
    public bool Enabled => Options != null;

    private static string Key(int rookHubUserId) => $"rookhub-access:{rookHubUserId}";

    public Task<bool> IsAllowedAsync(int rookHubUserId)
    {
        if (!Enabled) return Task.FromResult(false);
        if (cache.TryGetValue(Key(rookHubUserId), out bool known)) return Task.FromResult(known);
        // Gleichzeitige Anfragen desselben Nutzers teilen sich EINEN Aufruf; bewusst ohne den Abbruch der Anfrage, die
        // ihn zufällig ausgelöst hat.
        return _running.GetOrAdd(rookHubUserId, id => new Lazy<Task<bool>>(() => CheckAsync(id))).Value;
    }

    /// <summary>RookHub hat das Recht gerade bestätigt (Code eingelöst) — nicht gleich noch einmal fragen.</summary>
    public void Remember(int rookHubUserId) => cache.Set(Key(rookHubUserId), true, CacheTtl);

    /// <summary>Gilt die letzte Bestätigung noch? Für die Adminliste, ohne RookHub zu fragen.</summary>
    public bool IsRecentlyConfirmed(DateTime? confirmedAt) => Enabled && confirmedAt > DateTime.UtcNow - Grace;

    private async Task<bool> CheckAsync(int id)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            bool? answer = null;
            if (DateTime.UtcNow.Ticks >= Interlocked.Read(ref _downUntilTicks))
            {
                answer = await scope.ServiceProvider.GetRequiredService<RookHubClient>().IsAllowedAsync(id, CancellationToken.None);
                if (answer == null) Interlocked.Exchange(ref _downUntilTicks, (DateTime.UtcNow + DownPause).Ticks);
            }

            if (answer is { } allowed)
            {
                DateTime? confirmed = allowed ? DateTime.UtcNow : null;
                await db.AppUsers.Where(u => u.RookHubUserId == id)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.RookHubConfirmedAt, confirmed));
                if (!allowed) logger.LogInformation("RookHub: access ended for RookHub user {RookHubUserId}", id);
                // Ein Nein kürzer merken: wird das Recht wieder vergeben, soll es nicht minutenlang fehlen.
                cache.Set(Key(id), allowed, allowed ? CacheTtl : DownPause);
                return allowed;
            }

            var last = await db.AppUsers.Where(u => u.RookHubUserId == id).Select(u => u.RookHubConfirmedAt).FirstOrDefaultAsync();
            var stillValid = IsRecentlyConfirmed(last);
            cache.Set(Key(id), stillValid, DownPause);
            return stillValid;
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }
}
