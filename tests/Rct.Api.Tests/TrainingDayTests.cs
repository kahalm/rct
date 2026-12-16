using Microsoft.Extensions.DependencyInjection;
using Rct.Api.DTOs;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Rechenzeit je Konto und UTC-Tag: entsteht mit der Buchung, nie doppelt.</summary>
public class TrainingDayTests(TestDb db) : IClassFixture<TestDb>
{
    private readonly FakeClock _clock = new();

    private async Task<CalcPositionStateDto> PatchAsync(int user, int position, int seconds, string? token)
    {
        await using var sp = db.Services();
        await using var ctx = db.Open();
        return await new CalculationService(ctx, sp.GetRequiredService<RookHubAccessService>(), _clock)
            .PatchMetaAsync(user, db.Positions[position], new PatchCalcMetaDto { AddSeconds = seconds, SecondsToken = token }, isAdmin: false);
    }

    [Fact]
    public async Task RepeatedTransfer_CountsOnce_GrownOneOnlyTheDifference()
    {
        var u = await db.AddUserAsync();
        await PatchAsync(u, 0, 60, "a");
        await PatchAsync(u, 0, 60, "a");
        await PatchAsync(u, 0, 90, "a");
        var state = await PatchAsync(u, 0, 10, "b");
        Assert.Equal(100, state.SecondsSpent);
        Assert.Equal(100, Assert.Single(await db.DaysAsync(u)).Seconds);
    }

    [Fact]
    public async Task SavingTheTree_BooksItsSecondsToo_AndNothingWithoutTime()
    {
        var u = await db.AddUserAsync();
        await using var sp = db.Services();
        await using var ctx = db.Open();
        var service = new CalculationService(ctx, sp.GetRequiredService<RookHubAccessService>(), _clock);
        await service.SaveTreeAsync(u, db.Positions[0], new SaveCalcTreeDto { TreeJson = "{}" }, false);
        Assert.Empty(await db.DaysAsync(u));
        await service.SaveTreeAsync(u, db.Positions[0], new SaveCalcTreeDto { TreeJson = "{}", AddSeconds = 45, SecondsToken = "t" }, false);
        Assert.Equal(45, Assert.Single(await db.DaysAsync(u)).Seconds);
    }

    [Fact]
    public async Task Midnight_StartsANewUtcDay()
    {
        var u = await db.AddUserAsync();
        _clock.Now = new(2026, 12, 20, 23, 59, 59, TimeSpan.Zero);
        await PatchAsync(u, 0, 60, "a");
        // Ortszeit Wien 01:00, UTC erst 00:00 — es zählt der UTC-Tag.
        _clock.Now = new(2026, 12, 21, 1, 0, 1, TimeSpan.FromHours(1));
        await PatchAsync(u, 0, 60, "a");       // Wiederholung nach Mitternacht
        await PatchAsync(u, 0, 30, "b");
        Assert.Equal([(new DateOnly(2026, 12, 20), 60), (new DateOnly(2026, 12, 21), 30)], (await db.DaysAsync(u)).Select(d => (d.Day, d.Seconds)));
    }

    [Fact]
    public async Task SimultaneousTransfers_LoseNothing_AndDoubleNothing()
    {
        var u = await db.AddUserAsync();
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => PatchAsync(u, i % 4, 10, "same-" + i % 4)));
        Assert.Equal(40, Assert.Single(await db.DaysAsync(u)).Seconds);
    }

    [Fact]
    public async Task RookHubAccessCheckDuringSaving_DoesNotBlockItself()
    {
        // Kapitel-Stellung eines verbundenen Kontos: die Rechteabfrage schreibt in dieselbe Kontozeile.
        var u = await db.AddUserAsync(rookHubUserId: 7001);
        await using (var ctx = db.Open())
        {
            (await ctx.BookPuzzles.FindAsync(db.Positions[3]))!.Chapter = "C";
            await ctx.SaveChangesAsync();
        }
        try
        {
            await using var sp = db.Services(new AllowAll());
            await using var ctx = db.Open();
            var service = new CalculationService(ctx, sp.GetRequiredService<RookHubAccessService>(), _clock);
            await service.PatchMetaAsync(u, db.Positions[3], new PatchCalcMetaDto { AddSeconds = 5, SecondsToken = "c" }, false)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(5, Assert.Single(await db.DaysAsync(u)).Seconds);
        }
        finally
        {
            await using var ctx = db.Open();
            (await ctx.BookPuzzles.FindAsync(db.Positions[3]))!.Chapter = null;
            await ctx.SaveChangesAsync();
        }
    }

    private sealed class AllowAll : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent("{\"allowed\":true}", null, "application/json") });
    }
}
