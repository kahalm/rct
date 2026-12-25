using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    public const string JwtKey = "unit-test-signing-key-with-enough-length";
    public const string Password = "correct horse battery";
    private static readonly string PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4);

    private readonly string _schema = "rct_t_" + Guid.NewGuid().ToString("N")[..12];
    private string _connection = "";
    public int BookId;
    public List<int> Positions = [];

    public AppDbContext Open(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseMySql(_connection, new MySqlServerVersion(new Version(11, 0, 0)), o => o.EnableRetryOnFailure())
        .AddInterceptors(interceptors).Options);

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

    /// <summary>Konto mit dem Passwort <see cref="Password"/>; <paramref name="set"/> ändert, was der Test braucht.</summary>
    public async Task<AppUser> AddAccountAsync(Action<AppUser>? set = null)
    {
        await using var db = Open();
        var name = "a" + Guid.NewGuid().ToString("N")[..10];
        var user = new AppUser { Username = name, Email = name + "@t.local", PasswordHash = PasswordHash, SecurityStamp = AuthService.NewSecurityStamp() };
        set?.Invoke(user);
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task<AppUser> AccountAsync(int id)
    {
        await using var db = Open();
        return await db.AppUsers.AsNoTracking().SingleAsync(u => u.Id == id);
    }

    /// <summary>Eigenes Kalkulationsbuch mit diesen Stellungen, je Kapitel ab Nummer 1.</summary>
    public async Task<(int BookId, List<int> Ids)> AddBookAsync(params (string? Chapter, string Fen)[] positions)
    {
        await using var db = Open();
        var book = new Book { FileName = Guid.NewGuid().ToString("N"), DisplayName = "B", IsCalculation = true };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        var rounds = new Dictionary<string, int>();
        var ids = new List<int>();
        foreach (var (chapter, fen) in positions)
        {
            var round = rounds[chapter ?? ""] = rounds.GetValueOrDefault(chapter ?? "") + 1;
            var puzzle = new BookPuzzle { BookId = book.Id, Chapter = chapter, Round = round.ToString(), Fen = fen, Moves = "" };
            db.BookPuzzles.Add(puzzle);
            await db.SaveChangesAsync();
            ids.Add(puzzle.Id);
        }
        return (book.Id, ids);
    }

    public async Task AddTreeAsync(int userId, int bookId, int positionId)
    {
        await using var db = Open();
        db.CalculationTrees.Add(new CalculationTree { UserId = userId, BookId = bookId, BookPuzzleId = positionId, TreeJson = "{}", SecondsSpent = 60 });
        await db.SaveChangesAsync();
    }

    public async Task<List<int>> TreePositionsAsync(int userId)
    {
        await using var db = Open();
        return await db.CalculationTrees.Where(t => t.UserId == userId).OrderBy(t => t.BookPuzzleId).Select(t => t.BookPuzzleId).ToListAsync();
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

    /// <summary>Alles, was Trainer und Abgleich brauchen; <paramref name="http"/> spielt RookHub, <paramref name="mail"/> den Mailversand.</summary>
    public ServiceProvider Services(HttpMessageHandler? http = null, bool configured = true, string? videos = null, IEmailSender? mail = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Jwt:Key"] = JwtKey, ["Jwt:Issuer"] = "Rct", ["Jwt:Audience"] = "Rct", ["App:BaseUrl"] = "https://rct.example.org", ["Videos:Path"] = videos,
        };
        if (configured) (values["RookHub:BaseUrl"], values["RookHub:SharedSecret"]) = ("https://rookhub.example.org", Secret);
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var s = new ServiceCollection();
        s.AddLogging(b => b.ClearProviders());
        s.AddMemoryCache();
        s.AddSingleton<IConfiguration>(config);
        s.AddScoped(_ => Open());
        s.AddSingleton<RookHubAccessService>();
        s.AddScoped<AuthService>();
        s.AddScoped<ProfileService>();
        s.AddScoped<CalculationService>();
        s.AddScoped<RookHubLoginService>();
        s.AddSingleton(mail ?? new FakeMail());
        s.AddSingleton<VideoLibrary>();
        s.AddScoped<VideoService>();
        s.AddHttpClient<RookHubClient>().ConfigurePrimaryHttpMessageHandler(() => http ?? new FakeRookHub());
        return s.BuildServiceProvider();
    }
}

/// <summary>Lässt das nächste Speichern scheitern, bevor es die Datenbank erreicht.</summary>
public sealed class FailingSave : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
        throw new SaveFailedException();
}

public sealed class SaveFailedException : Exception;
