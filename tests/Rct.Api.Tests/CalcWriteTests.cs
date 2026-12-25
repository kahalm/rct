using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rct.Api.DTOs;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Zeit-Marken und nachgereichte Gerätekopien (braucht keine Datenbank).</summary>
public class CalcWriteRulesTests
{
    private static void Time(CalculationTree tree, int seconds, string token) =>
        CalculationService.ApplyMeta(tree, new PatchCalcMetaDto { AddSeconds = seconds, SecondsToken = token });

    private static void Patch(CalculationTree tree, PatchCalcMetaDto dto) =>
        CalculationService.ApplyMeta(tree, dto, CalculationService.IsNextReviewWrite(tree, dto));

    [Fact]
    public void AnEarlierToken_CountsOnce_EvenAfterNewerOnes()
    {
        var tree = new CalculationTree();
        Time(tree, 60, "a");
        Time(tree, 10, "b");
        Time(tree, 5, "c");
        Time(tree, 60, "a");            // spät nachgereicht
        Assert.Equal(75, tree.SecondsSpent);
        Time(tree, 90, "a");            // gewachsen: nur die Differenz
        Time(tree, 5, "c");
        Time(tree, 10, "b");
        Assert.Equal(105, tree.SecondsSpent);
        Assert.Equal(("c", 5), (tree.SecondsToken, tree.SecondsTokenApplied));
    }

    [Fact]
    public void ARowFromBefore_KeepsItsLastToken()
    {
        var tree = new CalculationTree { SecondsSpent = 60, SecondsToken = "a", SecondsTokenApplied = 60 };
        Time(tree, 10, "b");
        Time(tree, 60, "a");
        Assert.Equal(70, tree.SecondsSpent);
    }

    [Fact]
    public void TheTokenLog_IsBounded()
    {
        var tree = new CalculationTree();
        for (var i = 0; i < CalculationService.MaxSecondsTokenLog + 20; i++) Time(tree, 1, new string('t', 60) + i);
        Assert.Equal(CalculationService.MaxSecondsTokenLog + 20, tree.SecondsSpent);
        Assert.InRange(tree.SecondsTokenLog!.Length, 1, 10_000);
        Time(tree, 1, new string('t', 60) + 25);
        Assert.Equal(CalculationService.MaxSecondsTokenLog + 20, tree.SecondsSpent);
    }

    [Fact]
    public void ACopyFromADevice_SetsTheReview_OnlyWhileNobodyWroteSince()
    {
        var copy = new PatchCalcMetaDto { Grade = 3, AddSeconds = 7, SecondsToken = "a", ReviewWriteId = "copy", KnownReviewWriteIds = ["r1", "r2"] };

        var waiting = new CalculationTree { Grade = 1, ReviewWriteId = "r2" };
        Patch(waiting, copy);
        Assert.Equal((3, "copy", 7), (waiting.Grade, waiting.ReviewWriteId, waiting.SecondsSpent));

        var arrivedAndCleared = new CalculationTree { ReviewWriteId = "elsewhere" };
        Patch(arrivedAndCleared, copy);
        Assert.Equal((null, "elsewhere", 7), (arrivedAndCleared.Grade, arrivedAndCleared.ReviewWriteId, arrivedAndCleared.SecondsSpent));

        var untouched = new CalculationTree();
        Patch(untouched, new PatchCalcMetaDto { ChosenSan = "e4", ChosenUci = "e2e4", KnownReviewWriteIds = [null] });
        Assert.Equal("e4", untouched.ChosenSan);
        Assert.NotNull(untouched.ReviewWriteId);
    }

    [Fact]
    public void TimeAlone_DoesNotTouchTheReviewId()
    {
        var tree = new CalculationTree { ReviewWriteId = "r1" };
        Time(tree, 5, "a");
        Assert.Equal("r1", tree.ReviewWriteId);
    }
}

/// <summary>Dasselbe über die Datenbank: Kennungen kommen mit der Stellung zurück, auch nach dem Verwerfen.</summary>
public class CalcWriteDbTests(TestDb db) : IClassFixture<TestDb>
{
    private async Task<T> With<T>(Func<CalculationService, Task<T>> run)
    {
        await using var sp = db.Services();
        await using var ctx = db.Open();
        return await run(new CalculationService(ctx, sp.GetRequiredService<RookHubAccessService>(), new FakeClock()));
    }

    [Fact]
    public async Task TreeWriteId_FollowsSaveAndDiscard()
    {
        var u = await db.AddUserAsync();
        var id = db.Positions[0];
        await With(s => s.SaveTreeAsync(u, id, new SaveCalcTreeDto { TreeJson = "{}", TreeWriteId = "w1" }, false));
        Assert.Equal(("{}", "w1"), await With(async s => { var p = await s.GetPositionAsync(u, id, false); return (p.TreeJson!, p.TreeWriteId!); }));

        await With(async s => { await s.DeleteTreeAsync(u, id, false, treeWriteId: "w2"); return 0; });
        var discarded = await With(s => s.GetPositionAsync(u, id, false));
        Assert.Equal((null, "w2"), (discarded.TreeJson, discarded.TreeWriteId));

        await With(s => s.SaveTreeAsync(u, id, new SaveCalcTreeDto { TreeJson = "{}" }, false));   // Seite ohne Kennung
        Assert.NotEqual("w2", (await With(s => s.GetPositionAsync(u, id, false))).TreeWriteId);
        await Assert.ThrowsAsync<ArgumentException>(() => With(s => s.SaveTreeAsync(u, id, new SaveCalcTreeDto { TreeJson = "{}", TreeWriteId = new string('x', 65) }, false)));
    }

    [Fact]
    public async Task ACopySentTwice_CountsItsTimeOnce_AndTheDayToo()
    {
        var u = await db.AddUserAsync();
        var id = db.Positions[1];
        PatchCalcMetaDto Copy() => new() { Grade = 3, AddSeconds = 40, SecondsToken = "a", ReviewWriteId = "copy", KnownReviewWriteIds = [null] };
        await With(s => s.PatchMetaAsync(u, id, Copy(), false));
        await With(s => s.PatchMetaAsync(u, id, new PatchCalcMetaDto { AddSeconds = 5, SecondsToken = "b", ClearGrade = true }, false));
        var state = await With(s => s.PatchMetaAsync(u, id, Copy(), false));
        Assert.Equal((45, (int?)null), (state.SecondsSpent, state.Grade));
        Assert.Equal(45, Assert.Single(await db.DaysAsync(u)).Seconds);
    }
}
