using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rct.Api.DTOs;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>„Sign in with RookHub": die Zuordnung hängt allein an der RookHub-Id; verbinden und trennen brauchen ein Passwort.</summary>
public class RookHubLoginTests(TestDb db) : IClassFixture<TestDb>
{
    private static int _ids = 9000;
    private readonly FakeRookHub _rookHub = new() { Allowed = [] };
    private FakeMail _mail = new();

    private static int NewId() => Interlocked.Increment(ref _ids);

    private async Task<T> With<T>(Func<RookHubLoginService, Task<T>> work)
    {
        await using var sp = db.Services(_rookHub, mail: _mail);
        using var scope = sp.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<RookHubLoginService>());
    }

    /// <summary>Kehrt mit dem Einmal-Code dieses RookHub-Kontos zurück.</summary>
    private Task<AuthResponseDto?> CompleteAsync(int rookHubId, string name, RookHubFlowMode mode = RookHubFlowMode.Login, int? startedBy = null, int? signedIn = null)
    {
        _rookHub.Codes["code"] = (rookHubId, name);
        return With(s => s.CompleteAsync(RookHubFlowCookie.New(mode, startedBy, null), "code", signedIn, default));
    }

    private static async Task RefusedAsync(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<RookHubLoginException>(action)).Code);

    private Task MayLinkAsync(int user, string? password) => With(async s => { await s.EnsureMayLinkAsync(user, password); return true; });
    private Task UnlinkAsync(int user) => With(async s => { await s.UnlinkAsync(user); return true; });

    [Fact]
    public async Task FirstSignIn_CreatesAPlainAccount_TheNextOnesFindIt()
    {
        var id = NewId();
        var first = (await CompleteAsync(id, "Magnus" + id))!;
        var account = await db.AccountAsync(first.UserId);
        Assert.Equal((id, "Magnus" + id), (account.RookHubUserId, account.Username));
        Assert.Equal((false, null), (account.HasPassword, account.RealEmail));
        Assert.Equal((false, false, false), (account.IsAdmin, account.CourseAccess, account.IsTester));
        Assert.Equal(first.UserId, (await CompleteAsync(id, "renamed"))!.UserId);
    }

    [Fact]
    public async Task TheSameNameOrAddress_NeverOpensAnExistingAccount()
    {
        var existing = await db.AddAccountAsync();
        Assert.NotEqual(existing.Id, (await CompleteAsync(NewId(), existing.Username))!.UserId);
        var other = (await CompleteAsync(NewId(), existing.Email))!;
        Assert.NotEqual(existing.Id, other.UserId);
        Assert.DoesNotContain('@', other.Username);
        Assert.Null((await db.AccountAsync(existing.Id)).RookHubUserId);
    }

    [Fact]
    public async Task ACodeRookHubDoesNotAccept_SignsNobodyIn()
    {
        await RefusedAsync("rejected", () => With(s => s.CompleteAsync(RookHubFlowCookie.New(RookHubFlowMode.Login, null, null), "used", null, default)));
        _rookHub.Down = true;
        await RefusedAsync("unavailable", () => CompleteAsync(NewId(), "x"));
    }

    [Fact]
    public async Task Linking_NeedsThePassword_AndTheAccountThatStartedIt()
    {
        var (id, me) = (NewId(), await db.AddAccountAsync());
        await RefusedAsync("password", () => MayLinkAsync(me.Id, "wrong"));
        await RefusedAsync("password", () => MayLinkAsync(me.Id, null));
        await MayLinkAsync(me.Id, TestDb.Password);
        await RefusedAsync("otherAccount", () => CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, signedIn: me.Id + 1));
        await RefusedAsync("otherAccount", () => CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, signedIn: null));
        Assert.Null((await db.AccountAsync(me.Id)).RookHubUserId);

        Assert.Null(await CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, me.Id));
        Assert.Equal(me.Id, (await CompleteAsync(id, "x"))!.UserId);
        await RefusedAsync("alreadyLinked", () => MayLinkAsync(me.Id, TestDb.Password));
    }

    [Fact]
    public async Task ARookHubAccount_BelongsToOneAccountOnly()
    {
        var id = NewId();
        await db.AddAccountAsync(u => u.RookHubUserId = id);
        var me = await db.AddAccountAsync();
        await RefusedAsync("taken", () => CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, me.Id));
        Assert.Null((await db.AccountAsync(me.Id)).RookHubUserId);
    }

    [Fact]
    public async Task Confirming_WorksOnlyWithTheConnectedRookHubAccount()
    {
        var id = NewId();
        var me = await db.AddAccountAsync(u => (u.RookHubUserId, u.PasswordHash) = (id, ""));
        await RefusedAsync("differentRookHub", () => CompleteAsync(NewId(), "x", RookHubFlowMode.Confirm, me.Id, me.Id));
        Assert.Equal(me.Id, (await CompleteAsync(id, "x", RookHubFlowMode.Confirm, me.Id, me.Id))!.UserId);
    }

    [Fact]
    public async Task Disconnecting_NeedsAPasswordToSignInWith()
    {
        var id = NewId();
        var without = await db.AddAccountAsync(u => (u.RookHubUserId, u.PasswordHash) = (NewId(), ""));
        await RefusedAsync("noPassword", () => UnlinkAsync(without.Id));
        var with = await db.AddAccountAsync(u => u.RookHubUserId = id);
        await UnlinkAsync(with.Id);
        Assert.Null((await db.AccountAsync(with.Id)).RookHubUserId);
        Assert.NotEqual(with.Id, (await CompleteAsync(id, "x"))!.UserId);
    }

    private async Task<string?> ShownNameAsync(int user)
    {
        await using var sp = db.Services(_rookHub);
        using var scope = sp.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ProfileService>().GetAsync(user)).RookHubUsername;
    }

    [Fact]
    public async Task TheProfileShowsTheNameOfTheConnectedAccount_AsOfTheLastSignIn()
    {
        var id = NewId();
        var me = await db.AddAccountAsync(u => u.RookHubUserId = id);      // verbunden, bevor es den Namen gab
        Assert.Null(await ShownNameAsync(me.Id));
        await CompleteAsync(id, "Magnus");
        Assert.Equal("Magnus", await ShownNameAsync(me.Id));
        await CompleteAsync(id, "Renamed", RookHubFlowMode.Confirm, me.Id, me.Id);
        Assert.Equal("Renamed", await ShownNameAsync(me.Id));
        await UnlinkAsync(me.Id);
        Assert.Null((await db.AccountAsync(me.Id)).RookHubUsername);

        await CompleteAsync(id, new string('x', 300), RookHubFlowMode.Link, me.Id, me.Id);
        Assert.Equal(new string('x', AppUser.MaxRookHubUsername), await ShownNameAsync(me.Id));
        Assert.Equal("New", await ShownNameAsync((await CompleteAsync(NewId(), "New"))!.UserId));
    }

    [Fact]
    public async Task Connecting_TellsTheOwnerByMail()
    {
        var me = await db.AddAccountAsync();
        await CompleteAsync(NewId(), "Magnus", RookHubFlowMode.Link, me.Id, me.Id);
        await _mail.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var (to, text) = Assert.Single(_mail.Sent);
        Assert.Equal(me.Email, to);
        foreach (var part in new[] { me.Username, "Magnus", "https://rct.example.org/forgot-password" }) Assert.Contains(part, text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMailServerThatFailsOrHangs_DoesNotKeepAnyoneFromConnecting(bool fails)
    {
        var (id, me) = (NewId(), await db.AddAccountAsync());
        _mail = new() { Down = fails, Hold = new() };
        await CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, me.Id).WaitAsync(TimeSpan.FromSeconds(20));
        await _mail.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(id, (await db.AccountAsync(me.Id)).RookHubUserId);
        _mail.Hold.SetResult();
    }

    [Fact]
    public async Task NoMail_WithoutMailServer_WithoutAddress_OrWithoutANewConnection()
    {
        var id = NewId();
        _mail = new() { IsEnabled = false };
        var me = await db.AddAccountAsync();
        await CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, me.Id);

        var off = _mail;
        _mail = new();
        await CompleteAsync(id, "x");                                                       // nur anmelden
        await CompleteAsync(id, "x", RookHubFlowMode.Link, me.Id, me.Id);                   // schon verbunden
        var nameless = await db.AddAccountAsync(u => u.Email = $"rookhub-{u.Username}@rct.invalid");
        await CompleteAsync(NewId(), "x", RookHubFlowMode.Link, nameless.Id, nameless.Id);
        await Task.Delay(500);                                                              // der Versand läuft nebenher
        Assert.Empty(off.Sent);
        Assert.Empty(_mail.Sent);
    }

    [Fact]
    public async Task ASessionEnds_WhenRookHubSaysNo()
    {
        var id = NewId();
        await db.AddAccountAsync(u => (u.RookHubUserId, u.RookHubConfirmedAt) = (id, DateTime.UtcNow));
        await using var sp = db.Services(_rookHub);
        Assert.False(await sp.GetRequiredService<RookHubAccessService>().IsAllowedAsync(id));
        _rookHub.Allowed!.Add(id);
        await using var later = db.Services(_rookHub);
        Assert.True(await later.GetRequiredService<RookHubAccessService>().IsAllowedAsync(id));
    }
}

/// <summary>Das Cookie bindet den Vorgang an einen Browser (braucht keine Datenbank).</summary>
public class RookHubFlowCookieTests
{
    private static RookHubFlowCookie Cookie(string key = TestDb.JwtKey) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = key }).Build());

    private static string Written(RookHubFlow flow)
    {
        var context = new DefaultHttpContext();
        Cookie().Write(context.Response, flow);
        var header = context.Response.Headers.SetCookie.ToString();
        foreach (var part in new[] { "secure", "httponly", "samesite=lax", "path=/" }) Assert.Contains(part, header, StringComparison.OrdinalIgnoreCase);
        return Uri.UnescapeDataString(header.Split(';')[0].Split('=', 2)[1]);
    }

    private static RookHubFlow? Read(string value, string key = TestDb.JwtKey)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{RookHubFlowCookie.Name}={value}";
        return Cookie(key).Read(context.Request);
    }

    [Fact]
    public void OnlyAnUnchangedAndCurrentCookieCounts()
    {
        var flow = RookHubFlowCookie.New(RookHubFlowMode.Link, 5, "/profile");
        var value = Written(flow);
        Assert.Equal(flow, Read(value));
        Assert.Null(Read((value[0] == 'a' ? 'b' : 'a') + value[1..]));
        Assert.Null(Read(value, "another-signing-key-with-enough-length!"));
        Assert.Null(Read("x"));
        Assert.Null(Read(Written(flow with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) })));
    }

    [Theory]
    [InlineData("/trial?pos=3", true)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("", false)]
    public void ReturnsOnlyToPagesOfThisApp(string url, bool kept) =>
        Assert.Equal(kept ? url : null, RookHubFlowCookie.New(RookHubFlowMode.Login, null, url).ReturnUrl);
}
