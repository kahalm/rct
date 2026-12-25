using Microsoft.EntityFrameworkCore;
using Rct.Api.Models;

namespace Rct.Api.Data;

/// <summary>RCT-Datenkontext: nur Auth (AppUser) + Kalkulations-Trial (Book/BookPuzzle/CalculationTree).</summary>
public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<Book> Books => Set<Book>();
    public DbSet<BookPuzzle> BookPuzzles => Set<BookPuzzle>();
    public DbSet<CalculationTree> CalculationTrees => Set<CalculationTree>();
    public DbSet<TrainingDay> TrainingDays => Set<TrainingDay>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<ChapterRelease> ChapterReleases => Set<ChapterRelease>();

    /// <summary>
    /// Führt <paramref name="work"/> in EINER Transaktion aus: alles oder nichts, auch bei <c>ExecuteDelete</c> und
    /// <c>ExecuteUpdate</c>, die sonst sofort gelten. Nach einem Verbindungsabbruch beginnt die Arbeit von vorn, deshalb müssen alle
    /// Zeilen, die sie ändert, darin geladen werden.
    /// </summary>
    /// <param name="lockUserId">Sperrt zuerst diese Kontozeile: Schreibungen desselben Kontos laufen dann nacheinander.</param>
    public Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken ct = default, int? lockUserId = null) =>
        Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            ChangeTracker.Clear();     // eine Wiederholung beginnt mit frischen Zeilen
            await using var tx = await Database.BeginTransactionAsync(ct);
            if (lockUserId is { } userId)
                await Database.ExecuteSqlAsync($"SELECT Id FROM AppUsers WHERE Id = {userId} FOR UPDATE", ct);
            var result = await work();
            await tx.CommitAsync(ct);
            return result;
        });

    /// <summary>Jede Zeitspalte liest sich als UTC zurück (siehe <see cref="UtcDateTimeConverter"/>) — nur so trägt sie in der
    /// API ein „Z" und wird im Browser zur richtigen Ortszeit.</summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<UtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.Username).IsUnique();
            e.HasIndex(u => u.Email).IsUnique();   // E-Mail ist Pflicht → genau ein Konto je Adresse
            e.HasIndex(u => u.RookHubUserId).IsUnique();   // ein RookHub-Konto gehört zu höchstens einem RCT-Konto
        });

        modelBuilder.Entity<Book>(e =>
        {
            e.HasIndex(b => b.FileName).IsUnique();
        });

        modelBuilder.Entity<BookPuzzle>(e =>
        {
            e.HasIndex(bp => bp.BookId);
            e.HasOne(bp => bp.Book)
             .WithMany(b => b.Puzzles)
             .HasForeignKey(bp => bp.BookId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrainingDay>(e =>
        {
            e.HasIndex(d => new { d.UserId, d.Day }).IsUnique();
            e.HasOne(d => d.User).WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChapterRelease>(e =>
        {
            // Genau ein Termin-Eintrag je Kapitel eines Buches; geht mit dem Buch.
            e.HasIndex(r => new { r.BookId, r.Chapter }).IsUnique();
            e.HasOne(r => r.Book).WithMany().HasForeignKey(r => r.BookId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PasswordResetToken>(e =>
        {
            // Unique-Index auf TokenHash → O(1)-Lookup beim Einloesen; Tokens gehen mit dem User.
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.UserId);
            e.HasOne(t => t.User)
             .WithMany()
             .HasForeignKey(t => t.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CalculationTree>(e =>
        {
            e.HasOne(ct => ct.User).WithMany().HasForeignKey(ct => ct.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(ct => ct.Book).WithMany().HasForeignKey(ct => ct.BookId).OnDelete(DeleteBehavior.Cascade);
            // BookPuzzle hängt via Book schon am Cascade → zweiter Cascade-Pfad wäre in MySQL ein Fehler ⇒ Restrict.
            e.HasOne(ct => ct.BookPuzzle).WithMany().HasForeignKey(ct => ct.BookPuzzleId).OnDelete(DeleteBehavior.Restrict);
            e.Property(ct => ct.TreeJson).HasColumnType("LONGTEXT");
            e.Property(ct => ct.ChosenSan).HasMaxLength(20);
            e.Property(ct => ct.ChosenUci).HasMaxLength(10);
            e.Property(ct => ct.SecondsSpent).HasDefaultValue(0);
            e.Property(ct => ct.SecondsToken).HasMaxLength(64);
            e.Property(ct => ct.SecondsTokenApplied).HasDefaultValue(0);
            e.Property(ct => ct.SecondsTokenLog).HasColumnType("TEXT");
            e.Property(ct => ct.TreeWriteId).HasMaxLength(64);
            e.Property(ct => ct.ReviewWriteId).HasMaxLength(64);
            e.HasIndex(ct => new { ct.UserId, ct.BookPuzzleId }).IsUnique();
            e.HasIndex(ct => new { ct.UserId, ct.BookId });
        });
    }
}
