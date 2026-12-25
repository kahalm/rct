using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rct.Api.Data;
using Rct.Api.Models;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Jede Zeitspalte kommt als UTC aus der Datenbankschicht, die API schreibt sie mit „Z" (braucht keine Datenbank).</summary>
public class UtcDateTimeTests
{
    private static AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseMySql("Server=localhost;Database=x", new MariaDbServerVersion(new Version(11, 4))).Options);

    [Fact]
    public void EveryDateTimeColumn_ReadsBackAsUtc()
    {
        using var db = Context();
        var stored = new DateTime(2026, 12, 21, 4, 50, 0, DateTimeKind.Unspecified);
        var times = db.Model.GetEntityTypes().SelectMany(t => t.GetProperties())
            .Where(p => p.ClrType == typeof(DateTime) || p.ClrType == typeof(DateTime?)).ToList();

        Assert.Contains(times, p => p.DeclaringType.ClrType == typeof(ChapterRelease));
        Assert.All(times, p =>
        {
            var read = Assert.IsType<DateTime>(p.GetTypeMapping().Converter?.ConvertFromProvider(stored));
            Assert.Equal("\"2026-12-21T04:50:00Z\"", JsonSerializer.Serialize(read));
        });
    }

    [Fact]
    public void WritingBackTheReadValue_KeepsTheInstant_LocalTimesBecomeUtc()
    {
        var converter = new UtcDateTimeConverter();
        var utc = JsonSerializer.Deserialize<DateTime>("\"2026-12-21T04:50:00Z\"");
        var offset = JsonSerializer.Deserialize<DateTime>("\"2026-12-21T05:50:00+01:00\"");

        Assert.Equal(new DateTime(2026, 12, 21, 4, 50, 0), converter.ConvertToProvider(utc));
        Assert.Equal(new DateTime(2026, 12, 21, 4, 50, 0), converter.ConvertToProvider(offset));
    }
}
