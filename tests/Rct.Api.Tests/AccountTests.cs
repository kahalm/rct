using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rct.Api.Controllers;
using Rct.Api.DTOs;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Anmeldename und E-Mail bezeichnen immer genau ein Konto; wer sein Passwort kennt, kommt hinein.</summary>
public class AccountTests(TestDb db) : IClassFixture<TestDb>
{
    private async Task<T> With<TService, T>(Func<TService, Task<T>> work) where TService : notnull
    {
        await using var sp = db.Services();
        using var scope = sp.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<AuthResponseDto> RegisterAsync(string name, string email) =>
        With<AuthService, AuthResponseDto>(s => s.RegisterAsync(new RegisterDto { Username = name, Email = email, Password = "another password" }));

    private Task<AuthResponseDto> LoginAsync(string name, string password) =>
        With<AuthService, AuthResponseDto>(s => s.LoginAsync(new LoginDto { Username = name, Password = password }));

    private Task<ProfileDto> UpdateAsync(int user, UpdateProfileDto dto) => With<ProfileService, ProfileDto>(s => s.UpdateAsync(user, dto));

    private static string New(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task Register_AcrossNameAndEmail_IsRefused()
    {
        var name = New("mail") + "@t.local";
        var a = await db.AddAccountAsync();
        await db.AddAccountAsync(u => u.Username = name);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RegisterAsync(a.Email.ToUpperInvariant(), New("x") + "@t.local"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RegisterAsync(New("x"), name));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RegisterAsync("rookhub-5@rct.invalid", New("x") + "@t.local"));

        var own = New("own") + "@t.local";
        Assert.Equal(own, (await RegisterAsync(own, own)).Username);
    }

    [Fact]
    public async Task ProfileChange_AcrossNameAndEmail_IsRefused_TheOwnAddressIsFine()
    {
        var name = New("mail") + "@t.local";
        var a = await db.AddAccountAsync();
        await db.AddAccountAsync(u => u.Username = name);
        var me = await db.AddAccountAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateAsync(me.Id, new() { Username = a.Email }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateAsync(me.Id, new() { Email = name, CurrentPassword = TestDb.Password }));
        Assert.Equal(me.Email, (await UpdateAsync(me.Id, new() { Username = me.Email })).Username);
    }

    [Fact]
    public async Task ExistingAccountsWithTheSameNameAndEmail_BothStillSignIn()
    {
        var shared = New("both") + "@t.local";
        var older = await db.AddAccountAsync(u => (u.Username, u.PasswordHash) = (shared, BCrypt.Net.BCrypt.HashPassword("older password", 4)));
        var owner = await db.AddAccountAsync(u => u.Email = shared);
        Assert.Equal(owner.Id, (await LoginAsync(shared, TestDb.Password)).UserId);
        Assert.Equal(older.Id, (await LoginAsync(shared, "older password")).UserId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LoginAsync(shared, "wrong password"));
        // Das Profil schickt den unveränderten Namen mit; er steht dem Ändern der E-Mail nicht im Weg.
        var email = New("n") + "@t.local";
        Assert.Equal((shared, email), await With<ProfileService, (string, string)>(async s =>
        {
            var p = await s.UpdateAsync(older.Id, new() { Username = shared, Email = email, CurrentPassword = "older password" });
            return (p.Username, p.Email);
        }));
    }

    [Fact]
    public async Task Login_ByNameOrEmail_DeletedAccountsNever()
    {
        var a = await db.AddAccountAsync();
        Assert.Equal(a.Id, (await LoginAsync(a.Username.ToUpperInvariant(), TestDb.Password)).UserId);
        Assert.Equal(a.Id, (await LoginAsync(" " + a.Email.ToUpperInvariant(), TestDb.Password)).UserId);
        var gone = await db.AddAccountAsync(u => u.DeletedAt = DateTime.UtcNow);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LoginAsync(gone.Username, TestDb.Password));
        var rookHubOnly = await db.AddAccountAsync(u => u.PasswordHash = "");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LoginAsync(rookHubOnly.Username, ""));
    }

    /// <summary>Falsche Passwörter in Profil, Löschen, Verbinden und Passwortwechsel zählen gemeinsam je Konto: sie bremsen, sperren aber nicht.</summary>
    [Fact]
    public async Task WrongPasswordsInTheProfile_SlowDown_ButTheRightOneStillWorks()
    {
        var me = await db.AddAccountAsync();
        await using var sp = db.Services();
        using var scope = sp.CreateScope();
        var (profile, auth, rookHub) = (scope.ServiceProvider.GetRequiredService<ProfileService>(), scope.ServiceProvider.GetRequiredService<AuthService>(),
            scope.ServiceProvider.GetRequiredService<RookHubLoginService>());
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => profile.UpdateAsync(me.Id, new() { Email = "new@t.local", CurrentPassword = "guess" }));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => profile.DeleteAccountAsync(me.Id, "guess"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.ChangePasswordAsync(me.Id, new() { CurrentPassword = "guess", NewPassword = "x" }));
            await Assert.ThrowsAsync<RookHubLoginException>(() => rookHub.EnsureMayLinkAsync(me.Id, "guess"));
        }

        var watch = Stopwatch.StartNew();
        await profile.UpdateAsync(me.Id, new() { Email = New("new") + "@t.local", CurrentPassword = TestDb.Password });
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(30));

        Assert.False(sp.GetRequiredService<IMemoryCache>().TryGetValue($"password-fail:{me.Id}", out _));     // danach wieder ungebremst
    }

    [Fact]
    public async Task DeletingAnAccount_ThatFails_KeepsTheAnalyses()
    {
        var me = await db.AddAccountAsync(u => (u.RookHubUserId, u.RookHubUsername) = (7001, "Magnus"));
        await db.AddTreeAsync(me.Id, db.BookId, db.Positions[0]);
        await using var sp = db.Services();
        await using (var ctx = db.Open(new FailingSave()))
            await Assert.ThrowsAsync<SaveFailedException>(() => ActivatorUtilities.CreateInstance<ProfileService>(sp, ctx).DeleteAccountAsync(me.Id, TestDb.Password));
        Assert.Single(await db.TreePositionsAsync(me.Id));
        Assert.Null((await db.AccountAsync(me.Id)).DeletedAt);

        await using (var ctx = db.Open())
            await ActivatorUtilities.CreateInstance<ProfileService>(sp, ctx).DeleteAccountAsync(me.Id, TestDb.Password);
        Assert.Empty(await db.TreePositionsAsync(me.Id));
        var gone = await db.AccountAsync(me.Id);
        Assert.NotNull(gone.DeletedAt);
        Assert.Equal((null, $"deleted_user_{me.Id}"), (gone.RealEmail, gone.Username));
        Assert.Equal((null, null), (gone.RookHubUserId, gone.RookHubUsername));
    }

    [Fact]
    public async Task DeletingAnAccount_WhosePlaceholderNameIsTaken_StillWorks()
    {
        var me = await db.AddAccountAsync();
        await db.AddAccountAsync(u => u.Username = $"deleted_user_{me.Id}");
        await With<ProfileService, bool>(async s => { await s.DeleteAccountAsync(me.Id, TestDb.Password); return true; });
        Assert.StartsWith($"deleted_user_{me.Id}_", (await db.AccountAsync(me.Id)).Username);
    }
}

/// <summary>Jeder Endpunkt, der ein Passwort prüft, hat eine eigene enge Grenze je Adresse (braucht keine Datenbank).</summary>
public class PasswordEndpointLimitTests
{
    private static string? Policy(Type controller, string action)
    {
        var method = controller.GetMethod(action)!;
        return (method.GetCustomAttribute<EnableRateLimitingAttribute>() ?? controller.GetCustomAttribute<EnableRateLimitingAttribute>())?.PolicyName;
    }

    [Fact]
    public void EveryPasswordCheckIsLimited_TheProfileApartFromSigningIn()
    {
        Assert.Equal("auth", Policy(typeof(AuthController), nameof(AuthController.Login)));
        Assert.Equal("auth", Policy(typeof(AuthController), nameof(AuthController.ChangePassword)));
        Assert.Equal("auth", Policy(typeof(AuthController), nameof(AuthController.ResetInfo)));
        Assert.Equal("auth", Policy(typeof(RookHubAuthController), nameof(RookHubAuthController.StartLink)));
        // Sonst verbrauchten Änderungen am Profil die Versuche der Anmeldung (und umgekehrt).
        foreach (var action in new[] { nameof(ProfileController.Update), nameof(ProfileController.DeleteAccount) })
            Assert.Equal("profile", Policy(typeof(ProfileController), action));
        Assert.Null(Policy(typeof(ProfileController), nameof(ProfileController.Get)));
    }
}

/// <summary>Das Admin-Konto aus der Konfiguration entsteht nur, solange es keinen Admin gibt.</summary>
public class AdminSeederTests(TestDb db) : IClassFixture<TestDb>, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await using var ctx = db.Open();
        await ctx.AppUsers.ExecuteDeleteAsync();
    }
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<List<AppUser>> SeedAsync(string password = "first password", string name = "admin")
    {
        await using var ctx = db.Open();
        await AdminSeeder.SeedAsync(ctx, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ADMIN_USERNAME"] = name, ["ADMIN_PASSWORD"] = password, ["ADMIN_EMAIL"] = "admin@t.local" }).Build());
        return await ctx.AppUsers.AsNoTracking().Where(u => u.IsAdmin && u.DeletedAt == null).ToListAsync();
    }

    [Fact]
    public async Task FirstStartCreatesTheAdmin_LaterStartsChangeNothing()
    {
        var admin = Assert.Single(await SeedAsync());
        Assert.Equal(("admin", "admin@t.local"), (admin.Username, admin.Email));
        Assert.Equal(admin.PasswordHash, Assert.Single(await SeedAsync("another password")).PasswordHash);
    }

    [Fact]
    public async Task ARenamedAdmin_GetsNoSecondOneNextToIt()
    {
        var admin = Assert.Single(await SeedAsync());
        await using (var ctx = db.Open())
            await ctx.AppUsers.ExecuteUpdateAsync(u => u.SetProperty(x => x.Username, "boss").SetProperty(x => x.Email, "boss@t.local"));
        Assert.Equal(admin.Id, Assert.Single(await SeedAsync()).Id);
    }

    [Fact]
    public async Task WithoutAnyActiveAdmin_OneIsCreatedAgain()
    {
        await db.AddAccountAsync(u => { u.IsAdmin = true; u.DeletedAt = DateTime.UtcNow; });
        Assert.Single(await SeedAsync());
    }

    [Theory]
    [InlineData("change_me")]
    [InlineData("CHANGE_ME_please")]
    public async Task APlaceholderPassword_CreatesNothing(string password) => Assert.Empty(await SeedAsync(password));

    [Fact]
    public async Task ANameThatIsSomeoneElsesEmail_CreatesNothing()
    {
        await db.AddAccountAsync(u => u.Email = "boss@t.local");
        Assert.Empty(await SeedAsync(name: "Boss@t.local"));
    }
}
