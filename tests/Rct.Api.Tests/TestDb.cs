using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rct.Api.Data;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

public sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Eigenes Schema auf einer Wegwerf-MariaDB, mit allen Migrationen. Transaktionen und Sperren lassen sich ohne echte
/// Datenbank nicht prüfen. <c>RCT_TEST_MYSQL</c> ist Pflicht und nennt NUR den Server, nie die Live-Datenbank.</summary>
public sealed class TestDb : IAsyncLifetime
{
    public const string Secret = "unit-test-shared-secret-with-enough-length";

    private readonly string _schema = "rct_t_" + Guid.NewGuid().ToString("N")[..12];
    private string _connection = "";
    public int BookId;
    public List<int> Positions = [];

    public AppDbContext Open() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseMySql(_connection, new MySqlServerVersion(new Version(11, 0, 0)), o => o.EnableRetryOnFailure()).Options);

    public async Task InitializeAsync()
    {
        var server = Environment.GetEnvironmentVariable("RCT_TEST_MYSQL");
        if (string.IsNullOrWhiteSpace(server))
            throw new InvalidOperationException("RCT_TEST_MYSQL fehlt (Wegwerf-MariaDB, z. B. server=127.0.0.1;port=33991;user=root;password=test).");
        _connection = server.TrimEnd(';') + ";database=" + _schema;
        await using var db = Open();
        await db.Database.MigrateAsync();
        var book = new Book { FileName = "t.pgn", DisplayName = "T", IsCalculation = true };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        var puzzles = Enumerable.Range(1, 4).Select(i => new BookPuzzle
            { BookId = book.Id, Round = i.ToString(), Fen = "8/8/8/8/8/8/8/K1k5 w - - 0 1", Moves = "" }).ToList();
        db.BookPuzzles.AddRange(puzzles);
        await db.SaveChangesAsync();
        (BookId, Positions) = (book.Id, puzzles.Select(p => p.Id).ToList());
    }

    public async Task DisposeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureDeletedAsync();
    }

    public async Task<int> AddUserAsync(int? rookHubUserId = null)
    {
        await using var db = Open();
        var name = "u" + Guid.NewGuid().ToString("N")[..10];
        var user = new AppUser { Username = name, Email = name + "@t.local", PasswordHash = "x", RookHubUserId = rookHubUserId };
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    public async Task LinkAsync(int userId, int? rookHubUserId)
    {
        await using var db = Open();
        await db.AppUsers.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.RookHubUserId, rookHubUserId));
    }

    public async Task<List<TrainingDay>> DaysAsync(int userId)
    {
        await using var db = Open();
        return await db.TrainingDays.AsNoTracking().Where(d => d.UserId == userId).OrderBy(d => d.Day).ToListAsync();
    }

    /// <summary>Alles, was Trainer und Abgleich brauchen; <paramref name="http"/> spielt RookHub.</summary>
    public ServiceProvider Services(HttpMessageHandler? http = null, bool configured = true)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(configured ? new Dictionary<string, string?>
        {
            ["RookHub:BaseUrl"] = "https://rookhub.example.org", ["RookHub:SharedSecret"] = Secret,
        } : []).Build();
        var s = new ServiceCollection();
        s.AddLogging(b => b.ClearProviders());
        s.AddMemoryCache();
        s.AddSingleton<IConfiguration>(config);
        s.AddScoped(_ => Open());
        s.AddSingleton<RookHubAccessService>();
        s.AddHttpClient<RookHubClient>().ConfigurePrimaryHttpMessageHandler(() => http ?? new FakeRookHub());
        return s.BuildServiceProvider();
    }
}
