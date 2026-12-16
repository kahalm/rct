using Microsoft.EntityFrameworkCore;
using Rct.Api.Data;

namespace Rct.Api.Services;

/// <summary>
/// Meldet die Rechenzeit verbundener Konten an RookHub: Konto-Nummer, UTC-Tag, TAGESSUMME. Läuft nur im Hintergrund — das
/// Speichern im Trainer kennt diesen Dienst nicht und wartet nie auf RookHub.
///
/// <list type="bullet">
/// <item>Offen ist jeder Tag mit <c>Seconds &gt; SyncedSeconds</c>; das steht in der Datenbank. Nach einem Ausfall, einem Neustart
/// oder einer späten Verbindung holt der nächste Lauf alles nach.</item>
/// <item>RookHub behält je Tag die höhere Summe: eine Meldung, deren Antwort verloren ging, darf noch einmal kommen.</item>
/// <item>Gefragt wird nur, wer JETZT verbunden ist. Nach dem Trennen geht nichts mehr hinaus.</item>
/// </list>
/// </summary>
public sealed class RookHubTrainingSync(
    IServiceScopeFactory scopes, IConfiguration config, ILogger<RookHubTrainingSync> logger, TimeProvider? clock = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaxPause = TimeSpan.FromHours(1);
    public const int BatchSize = 100;

    // Konten, die RookHub gerade nicht annimmt (z. B. Recht entzogen): erst nach einer Stunde wieder versuchen.
    private readonly Dictionary<int, DateTimeOffset> _ignoredUntil = [];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (RookHubOptions.Load(config) == null) return;
        var pause = Interval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pause, stoppingToken);
                pause = NextPause(pause, await RunOnceAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Eine unbehandelte Ausnahme hier beendete die ganze API.
                logger.LogError(ex, "RookHub: training time sync failed");
                pause = NextPause(pause, false);
            }
        }
    }

    internal static TimeSpan NextPause(TimeSpan last, bool ok) =>
        ok ? Interval : last * 2 < MaxPause ? last * 2 : MaxPause;

    /// <summary>Ein Lauf über alle offenen Tage. <c>false</c> = RookHub hat eine Meldung nicht angenommen; der Rest bleibt offen.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var client = scope.ServiceProvider.GetRequiredService<RookHubClient>();
        var now = _clock.GetUtcNow();
        var skip = _ignoredUntil.Where(i => i.Value > now).Select(i => i.Key).ToList();

        for (var after = 0; ;)
        {
            var batch = await (
                from d in db.TrainingDays.AsNoTracking()
                join u in db.AppUsers on d.UserId equals u.Id
                where d.Id > after && d.Seconds > d.SyncedSeconds && u.DeletedAt == null && u.RookHubUserId != null
                    && (d.SyncedRookHubUserId == null || d.SyncedRookHubUserId == u.RookHubUserId)
                    && !skip.Contains(u.RookHubUserId!.Value)
                orderby d.Id
                select new { d.Id, d.Day, d.Seconds, RookHubUserId = u.RookHubUserId!.Value }).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) return true;

            var ignored = await client.SendTrainingAsync(
                batch.Select(d => new RookHubClient.TrainingEntry(d.RookHubUserId, d.Day, d.Seconds)).ToList(), ct);
            if (ignored == null) return false;
            foreach (var id in ignored) _ignoredUntil[id] = now + MaxPause;
            foreach (var d in batch.Where(d => !ignored.Contains(d.RookHubUserId)))
                // Nur die gemeldete Summe bestätigen: inzwischen dazugekommene Sekunden bleiben offen.
                await db.TrainingDays.Where(x => x.Id == d.Id).ExecuteUpdateAsync(x => x
                    .SetProperty(t => t.SyncedSeconds, d.Seconds).SetProperty(t => t.SyncedRookHubUserId, d.RookHubUserId), ct);
            after = batch[^1].Id;
        }
    }
}
