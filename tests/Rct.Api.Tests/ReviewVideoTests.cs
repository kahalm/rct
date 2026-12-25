using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rct.Api.DTOs;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Adressen der Review-Videos: signiert, an Konto, Stellung und Video gebunden, bei jedem Abruf neu geprüft.</summary>
public sealed class ReviewVideoTests(TestDb db) : IClassFixture<TestDb>, IDisposable
{
    private const string VideoId = "abcdefghijk";
    private const string Prefix = "/api/videos/";
    private readonly string _folder = Directory.CreateTempSubdirectory("rct-videos-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Jeder Aufruf mit leerem Speicher: sonst gälte die letzte Prüfung noch eine Minute.</summary>
    private async Task<T> With<T>(Func<VideoService, Task<T>> work, bool folder = true)
    {
        await using var sp = db.Services(videos: folder ? _folder : null);
        using var scope = sp.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<VideoService>());
    }

    private Task<ChapterVideoDto> LinkAsync(int user, int position) => With(s => s.GetForPositionAsync(user, position, false));
    private Task<(bool Allowed, string? Path)> OpenAsync(string token) => With(s => s.ResolveAsync(token));

    private string AddFile(string name = $"Breakdown [{VideoId}].mp4")
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "video");
        return path;
    }

    private async Task<(int Book, int Position, int User)> ChapterAsync(string url = "https://youtu.be/" + VideoId)
    {
        var (book, ids) = await db.AddBookAsync(("K", "8/8/8/8/8/8/8/K1k5 w - - 0 1"));
        await using var ctx = db.Open();
        ctx.ChapterReleases.Add(new ChapterRelease { BookId = book, Chapter = "K", VideoUrl = url });
        await ctx.SaveChangesAsync();
        return (book, ids[0], (await db.AddAccountAsync(u => u.CourseAccess = true)).Id);
    }

    [Fact]
    public async Task TheLinkOpensTheFile_ButNamesNeitherVideoNorIsItALogin()
    {
        var file = AddFile();
        var (_, position, user) = await ChapterAsync();
        var link = await LinkAsync(user, position);
        Assert.Equal(ChapterVideoStatus.Ready, link.Status);
        Assert.StartsWith(Prefix, link.Url);
        Assert.DoesNotContain(VideoId, link.Url);
        Assert.Equal((true, file), await OpenAsync(link.Url![Prefix.Length..]));
    }

    [Fact]
    public async Task ChangedOrExpiredLinks_AreRefused()
    {
        AddFile();
        var (_, position, user) = await ChapterAsync();
        var token = (await LinkAsync(user, position)).Url![Prefix.Length..];
        var parts = token.Split('.');
        string Join(params string[] p) => string.Join('.', p);
        foreach (var bad in new[] { "", "x", token + "x", Join(["" + (user + 1), .. parts[1..]]), Join([parts[0], "" + (position + 1), .. parts[2..]]),
                     Join([.. parts[..2], "" + (long.Parse(parts[2]) + 60), .. parts[3..]]) })
            Assert.Equal((false, null), await OpenAsync(bad));

        // Richtig signiert, aber abgelaufen.
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(TestDb.JwtKey), 32, info: "rct-video-link-v1"u8.ToArray());
        string Signed(long expires)
        {
            var payload = Join(parts[0], parts[1], "" + expires, parts[3]);
            return payload + "." + WebEncoders.Base64UrlEncode(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("link:" + payload)));
        }
        Assert.True((await OpenAsync(Signed(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()))).Allowed);
        Assert.False((await OpenAsync(Signed(DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeSeconds()))).Allowed);
    }

    [Theory]
    [InlineData("access")]
    [InlineData("password")]
    [InlineData("deleted")]
    [InlineData("release")]
    [InlineData("video")]
    public async Task ALinkEnds_WhenItsReasonIsGone(string change)
    {
        AddFile();
        var (book, position, user) = await ChapterAsync();
        var token = (await LinkAsync(user, position)).Url![Prefix.Length..];
        Assert.True((await OpenAsync(token)).Allowed);
        await using (var ctx = db.Open())
        {
            var account = await ctx.AppUsers.SingleAsync(u => u.Id == user);
            var release = await ctx.ChapterReleases.SingleAsync(r => r.BookId == book);
            switch (change)
            {
                case "access": account.CourseAccess = false; break;
                case "password": AuthService.SetPassword(account, "a new password"); break;
                case "deleted": account.DeletedAt = DateTime.UtcNow; break;
                case "release": release.ReleaseAt = DateTime.UtcNow.AddDays(1); break;
                case "video": release.VideoUrl = "https://youtu.be/ABCDEFGHIJK"; break;
            }
            await ctx.SaveChangesAsync();
        }
        Assert.Equal((false, null), await OpenAsync(token));
    }

    [Fact]
    public async Task WithoutFileFolderOrAccess_ThereIsNoLink()
    {
        var (_, position, user) = await ChapterAsync();
        AddFile("without id.mp4");
        Assert.Equal((ChapterVideoStatus.Preparing, null), ((await LinkAsync(user, position)).Status, (await LinkAsync(user, position)).Url));
        Assert.Equal(ChapterVideoStatus.Unavailable, (await With(s => s.GetForPositionAsync(user, position, false), folder: false)).Status);
        var stranger = (await db.AddAccountAsync()).Id;
        await Assert.ThrowsAsync<KeyNotFoundException>(() => LinkAsync(stranger, position));
    }
}
