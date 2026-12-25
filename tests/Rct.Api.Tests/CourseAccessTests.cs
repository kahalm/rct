using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rct.Api.DTOs;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Wer welche Kapitel sieht. Die Regel steht in der Liste (Datenbankfilter) und an der einzelnen Stellung; beide müssen dasselbe sagen.</summary>
public class CourseAccessTests(TestDb db) : IClassFixture<TestDb>
{
    private const string A = "8/8/8/8/8/8/8/K1k5 w - - 0 1";
    private const string B = "8/8/8/8/8/8/8/K2k4 w - - 0 1";
    private const string C = "8/8/8/8/8/8/8/K3k3 w - - 0 1";
    private const string Youtube = "https://www.youtube.com/watch?v=abcdefghijk";

    private async Task<T> With<T>(Func<CalculationService, Task<T>> work, FakeRookHub? rookHub = null)
    {
        await using var sp = db.Services(rookHub);
        using var scope = sp.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CalculationService>());
    }

    private async Task<bool> InListAsync(int user, int book, int position, bool admin = false, FakeRookHub? rookHub = null) =>
        (await With(s => s.GetBookAsync(user, book, admin), rookHub)).Positions.Any(p => p.Id == position);

    private async Task<bool> OpensAsync(int user, int position, bool admin = false, FakeRookHub? rookHub = null)
    {
        try { return (await With(s => s.GetPositionAsync(user, position, admin), rookHub)).Id == position; }
        catch (KeyNotFoundException) { return false; }
    }

    private async Task ReleaseAsync(int book, int? release, int? tester, string? video = null)
    {
        await using var ctx = db.Open();
        static DateTime? In(int? hours) => hours is { } h ? DateTime.UtcNow.AddHours(h) : null;
        ctx.ChapterReleases.Add(new ChapterRelease { BookId = book, Chapter = "K", ReleaseAt = In(release), TesterReleaseAt = In(tester), VideoUrl = video });
        await ctx.SaveChangesAsync();
    }

    /// <summary>Termine in Stunden ab jetzt (null = keiner), je für Teilnehmer und Tester.</summary>
    [Theory]
    [InlineData(null, null, true, true)]
    [InlineData(-1, null, true, true)]
    [InlineData(1, null, false, false)]
    [InlineData(null, -1, false, true)]
    [InlineData(null, 1, false, false)]
    [InlineData(1, -1, false, true)]
    [InlineData(-1, 1, true, true)]
    [InlineData(1, 1, false, false)]
    [InlineData(-1, -1, true, true)]
    public async Task ReleaseDates_ListAndSinglePositionAgree(int? release, int? testerRelease, bool forAll, bool forTesters)
    {
        var (book, ids) = await db.AddBookAsync(("K", A));
        await ReleaseAsync(book, release, testerRelease);
        var member = (await db.AddAccountAsync(u => u.CourseAccess = true)).Id;
        var tester = (await db.AddAccountAsync(u => u.IsTester = true)).Id;
        Assert.Equal((forAll, forAll), (await InListAsync(member, book, ids[0]), await OpensAsync(member, ids[0])));
        Assert.Equal((forTesters, forTesters), (await InListAsync(tester, book, ids[0]), await OpensAsync(tester, ids[0])));
        Assert.Equal((true, true), (await InListAsync(member, book, ids[0], admin: true), await OpensAsync(member, ids[0], admin: true)));
    }

    [Fact]
    public async Task WithoutCourseAccess_OnlyTheTrial_AndNoWayAroundIt()
    {
        var (book, ids) = await db.AddBookAsync((null, A), ("K", B));
        await ReleaseAsync(book, -1, -1, Youtube);
        var u = (await db.AddAccountAsync()).Id;
        var list = await With(s => s.GetBookAsync(u, book, false));
        Assert.Equal([ids[0]], list.Positions.Select(p => p.Id));
        Assert.Equal([null], list.Chapters.Select(c => c.Chapter));
        Assert.False(list.CourseAccess);

        Assert.True(await OpensAsync(u, ids[0]));
        Assert.False(await OpensAsync(u, ids[1]));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => With(s => s.SaveTreeAsync(u, ids[1], new SaveCalcTreeDto { TreeJson = "{}" }, false)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => With(s => s.PatchMetaAsync(u, ids[1], new PatchCalcMetaDto { Grade = 1 }, false)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => With(s => s.GetReviewVideoUrlAsync(u, ids[1], false)));
    }

    [Fact]
    public async Task TheVideoAddress_GoesToAdminsOnly()
    {
        var (book, _) = await db.AddBookAsync((null, A), ("K", B));
        await ReleaseAsync(book, -1, null, Youtube);
        var u = (await db.AddAccountAsync(x => x.CourseAccess = true)).Id;
        var forMember = (await With(s => s.GetBookAsync(u, book, false))).Chapters;
        Assert.All(forMember, c => Assert.Equal((true, null), (c.HasVideo, c.VideoUrl)));
        Assert.Equal([CalculationService.TrialVideoUrl, Youtube], (await With(s => s.GetBookAsync(u, book, true))).Chapters.Select(c => c.VideoUrl));
    }

    [Fact]
    public async Task ARookHubRight_OpensTheCourse_WithoutBeingWrittenDown()
    {
        var (book, ids) = await db.AddBookAsync(("K", A));
        var yes = (await db.AddAccountAsync(u => u.RookHubUserId = 8101)).Id;
        var no = (await db.AddAccountAsync(u => u.RookHubUserId = 8102)).Id;
        var rookHub = new FakeRookHub { Allowed = [8101] };
        Assert.Equal((true, true), (await InListAsync(yes, book, ids[0], rookHub: rookHub), await OpensAsync(yes, ids[0], rookHub: rookHub)));
        Assert.Equal((false, false), (await InListAsync(no, book, ids[0], rookHub: rookHub), await OpensAsync(no, ids[0], rookHub: rookHub)));
        var account = await db.AccountAsync(yes);
        Assert.Equal((false, false, false), (account.CourseAccess, account.IsTester, account.IsAdmin));

        // Antwortet RookHub nicht, zählt die letzte Bestätigung weiter; ohne Bestätigung bleibt der Kurs zu.
        var silent = new FakeRookHub { Down = true };
        Assert.True(await OpensAsync(yes, ids[0], rookHub: silent));
        Assert.False(await OpensAsync(no, ids[0], rookHub: silent));
        rookHub.Allowed.Clear();
        Assert.False(await OpensAsync(yes, ids[0], rookHub: rookHub));
        Assert.False(await OpensAsync(yes, ids[0], rookHub: silent));
    }

    // ---------- Kapitel bearbeiten ----------

    private static List<FenListParser.ParsedFen> Fens(params string[] fens) => FenListParser.Parse(string.Join('\n', fens)).Positions;

    [Fact]
    public async Task EditingAChapter_KeepsTheAnalysesOfUnchangedPositions()
    {
        var (book, ids) = await db.AddBookAsync(("K", A), ("K", B));
        var u = await db.AddUserAsync();
        await db.AddTreeAsync(u, book, ids[0]);
        await db.AddTreeAsync(u, book, ids[1]);
        await ReleaseAsync(book, 1, null, Youtube);

        // umbenannt, umgestellt, kommentiert, eine Stellung dazu
        var result = await With(s => s.ReplaceChapterAsync(book, "K", "Neu", Fens(B + " | Hinweis", C, A), null, null, Youtube));
        Assert.Equal((2, 1, 0), result);
        Assert.Equal(ids, await db.TreePositionsAsync(u));
        await using var ctx = db.Open();
        var rows = await ctx.BookPuzzles.Where(p => p.BookId == book).OrderBy(p => p.Round).ToListAsync();
        Assert.Equal([B, C, A], rows.Select(r => r.Fen));
        Assert.Equal([ids[1], ids[0]], new[] { rows[0].Id, rows[2].Id });
        Assert.All(rows, r => Assert.Equal("Neu", r.Chapter));
        var release = Assert.Single(await ctx.ChapterReleases.Where(r => r.BookId == book).ToListAsync());
        Assert.Equal(("Neu", null), (release.Chapter, release.ReleaseAt));
    }

    [Fact]
    public async Task EditingAChapter_RemovesOnlyTheAnalysesOfDroppedPositions()
    {
        var (book, ids) = await db.AddBookAsync(("K", A), ("K", B), ("L", B));
        var u = await db.AddUserAsync();
        foreach (var id in ids) await db.AddTreeAsync(u, book, id);
        Assert.Equal((1, 1, 1), await With(s => s.ReplaceChapterAsync(book, "K", "K", Fens(A, C), null, null, null)));
        Assert.Equal([ids[0], ids[2]], await db.TreePositionsAsync(u));
    }

    [Fact]
    public async Task EditingAChapter_ThatFails_ChangesNothing()
    {
        var (book, ids) = await db.AddBookAsync(("K", A), ("K", B));
        var u = await db.AddUserAsync();
        foreach (var id in ids) await db.AddTreeAsync(u, book, id);
        await using (var sp = db.Services())
        await using (var ctx = db.Open(new FailingSave()))
            await Assert.ThrowsAsync<SaveFailedException>(() => ActivatorUtilities.CreateInstance<CalculationService>(sp, ctx)
                .ReplaceChapterAsync(book, "K", "K", Fens(C), null, null, null));
        Assert.Equal(ids, await db.TreePositionsAsync(u));
        await using var check = db.Open();
        Assert.Equal([A, B], await check.BookPuzzles.Where(p => p.BookId == book).OrderBy(p => p.Id).Select(p => p.Fen).ToListAsync());
    }

    [Fact]
    public async Task EditingAChapter_RefusesUnknownAndTakenNames()
    {
        var (book, _) = await db.AddBookAsync(("K", A), ("L", B));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => With(s => s.ReplaceChapterAsync(book, "X", "Y", Fens(A), null, null, null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => With(s => s.ReplaceChapterAsync(book, "K", "L", Fens(A), null, null, null)));
        await Assert.ThrowsAsync<ArgumentException>(() => With(s => s.ReplaceChapterAsync(book, "K", "K", [], null, null, null)));
    }
}
