using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Meldung der Tagessummen an RookHub: nur verbundene Konten, wiederholbar, mit Nachholen.</summary>
public class RookHubTrainingSyncTests(TestDb db) : IClassFixture<TestDb>, IAsyncLifetime
{
    private static readonly DateOnly Day = new(2026, 12, 20);
    private static int _rookHubIds = 100;

    private readonly FakeRookHub _rookHub = new();
    private readonly FakeClock _clock = new();

    public async Task InitializeAsync()
    {
        await using var ctx = db.Open();
        await ctx.TrainingDays.ExecuteDeleteAsync();
    }
    public Task DisposeAsync() => Task.CompletedTask;

    private RookHubTrainingSync Sync()
    {
        var sp = db.Services(_rookHub);
        return new(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IConfiguration>(), NullLogger<RookHubTrainingSync>.Instance, _clock);
    }

    private static int NewRookHubId() => Interlocked.Increment(ref _rookHubIds);

    private async Task AddAsync(int user, DateOnly day, int seconds)
    {
        await using var ctx = db.Open();
        var row = await ctx.TrainingDays.FirstOrDefaultAsync(d => d.UserId == user && d.Day == day);
        if (row == null) ctx.TrainingDays.Add(row = new TrainingDay { UserId = user, Day = day });
        row.Seconds += seconds;
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task SendsDaySumsOnce_AndOnlyAccountDayAndSeconds()
    {
        var rh = NewRookHubId();
        var u = await db.AddUserAsync(rh);
        await AddAsync(u, Day, 600);
        var sync = Sync();
        Assert.True(await sync.RunOnceAsync(default));
        Assert.True(await sync.RunOnceAsync(default));
        var entry = Assert.Single(JsonDocument.Parse(Assert.Single(_rookHub.Bodies)).RootElement.GetProperty("days").EnumerateArray());
        Assert.Equal(["day", "seconds", "userId"], entry.EnumerateObject().Select(p => p.Name).Order());

        await AddAsync(u, Day, 30);
        Assert.True(await sync.RunOnceAsync(default));
        Assert.Equal(630, _rookHub.Stored[(rh, "2026-12-20")]);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("secret")]
    [InlineData("lost")]
    public async Task Failure_KeepsTheDays_AndTheNextRunCatchesUp(string kind)
    {
        var rh = NewRookHubId();
        var u = await db.AddUserAsync(rh);
        await AddAsync(u, Day.AddDays(-1), 100);
        (_rookHub.Down, _rookHub.LoseAnswer) = (kind == "down", kind == "lost");
        if (kind == "secret") _rookHub.Secret = "another-secret-that-is-long-enough-too";
        var sync = Sync();
        Assert.False(await sync.RunOnceAsync(default));
        Assert.Equal(0, Assert.Single(await db.DaysAsync(u)).SyncedSeconds);

        (_rookHub.Down, _rookHub.LoseAnswer, _rookHub.Secret) = (false, false, TestDb.Secret);
        await AddAsync(u, Day, 50);
        Assert.True(await sync.RunOnceAsync(default));
        Assert.Equal((100, 50), (_rookHub.Stored[(rh, "2026-12-19")], _rookHub.Stored[(rh, "2026-12-20")]));
        Assert.All(await db.DaysAsync(u), d => Assert.Equal(d.Seconds, d.SyncedSeconds));
    }

    [Fact]
    public async Task UnlinkedAccount_SendsNothing_LinkedLater_CatchesUp_AfterUnlink_NothingMore()
    {
        var u = await db.AddUserAsync();
        await AddAsync(u, Day.AddDays(-5), 200);
        var sync = Sync();
        Assert.True(await sync.RunOnceAsync(default));
        Assert.Empty(_rookHub.Bodies);

        var rh = NewRookHubId();
        await db.LinkAsync(u, rh);
        await sync.RunOnceAsync(default);
        Assert.Equal(200, _rookHub.Stored[(rh, "2026-12-15")]);

        await db.LinkAsync(u, null);
        await AddAsync(u, Day, 70);
        await sync.RunOnceAsync(default);
        Assert.Single(_rookHub.Stored);
    }

    [Fact]
    public async Task ReportedDay_NeverGoesToAnotherRookHubAccount()
    {
        var (first, second) = (NewRookHubId(), NewRookHubId());
        var u = await db.AddUserAsync(first);
        await AddAsync(u, Day, 10);
        var sync = Sync();
        await sync.RunOnceAsync(default);
        await db.LinkAsync(u, second);
        await AddAsync(u, Day, 10);
        await AddAsync(u, Day.AddDays(1), 5);
        await sync.RunOnceAsync(default);
        Assert.Equal([((first, "2026-12-20"), 10), ((second, "2026-12-21"), 5)], _rookHub.Stored.OrderBy(s => s.Key.User).Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public async Task RefusedAccount_StaysOpen_DoesNotHoldUpOthers_AndIsRetriedLater()
    {
        var (no, yes) = (NewRookHubId(), NewRookHubId());
        var refused = await db.AddUserAsync(no);
        await AddAsync(refused, Day, 10);
        await AddAsync(await db.AddUserAsync(yes), Day, 20);
        _rookHub.Refuses.Add(no);
        var sync = Sync();
        Assert.True(await sync.RunOnceAsync(default));
        Assert.Equal((yes, "2026-12-20"), Assert.Single(_rookHub.Stored).Key);
        Assert.Equal(0, Assert.Single(await db.DaysAsync(refused)).SyncedSeconds);

        _rookHub.Refuses.Clear();
        await sync.RunOnceAsync(default);
        Assert.Single(_rookHub.Bodies);                // noch in der Pause
        _clock.Now += RookHubTrainingSync.MaxPause;
        await sync.RunOnceAsync(default);
        Assert.Equal(10, _rookHub.Stored[(no, "2026-12-20")]);
    }

    [Fact]
    public async Task ManyOpenDays_GoOutInBatches()
    {
        var u = await db.AddUserAsync(NewRookHubId());
        await using (var ctx = db.Open())
        {
            ctx.TrainingDays.AddRange(Enumerable.Range(0, RookHubTrainingSync.BatchSize + 5)
                .Select(i => new TrainingDay { UserId = u, Day = Day.AddDays(-i), Seconds = 60 }));
            await ctx.SaveChangesAsync();
        }
        Assert.True(await Sync().RunOnceAsync(default));
        Assert.Equal((2, RookHubTrainingSync.BatchSize + 5), (_rookHub.Bodies.Count, _rookHub.Stored.Count));
    }

    [Fact]
    public async Task DeletingTheAccount_RemovesItsDays()
    {
        var u = await db.AddUserAsync(NewRookHubId());
        await AddAsync(u, Day, 60);
        await using var ctx = db.Open();
        var user = (await ctx.AppUsers.FindAsync(u))!;
        AuthService.SetPassword(user, "long enough password");
        await ctx.SaveChangesAsync();
        using var sp = db.Services();
        await new ProfileService(ctx, NullLogger<ProfileService>.Instance, sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>())
            .DeleteAccountAsync(u, "long enough password");
        Assert.Empty(await db.DaysAsync(u));
    }

    [Fact]
    public void Pause_DoublesUpToAnHour_AndResets()
    {
        var p = RookHubTrainingSync.Interval;
        for (var i = 0; i < 10; i++) p = RookHubTrainingSync.NextPause(p, ok: false);
        Assert.Equal(RookHubTrainingSync.MaxPause, p);
        Assert.Equal(RookHubTrainingSync.Interval, RookHubTrainingSync.NextPause(p, ok: true));
    }
}
