using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rct.Api.Models;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Reset-Links: nur per Mail, einmal, eine Stunde lang. Fremde Anfragen schaden dem Besitzer nicht.</summary>
public class PasswordResetTests(TestDb db) : IClassFixture<TestDb>, IAsyncLifetime
{
    private const string NewPassword = "a brand new password";

    private sealed class FakeMail : IEmailSender
    {
        public readonly List<(string To, string Text)> Sent = [];
        public bool Down;
        /// <summary>Hält den Versand an, bis der Test ihn freigibt.</summary>
        public TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEnabled => true;

        public async Task SendAsync(string toEmail, string subject, string htmlBody, string textBody, CancellationToken ct = default)
        {
            if (Down) throw new IOException("smtp down");
            lock (Sent) Sent.Add((toEmail, textBody));
            Started.TrySetResult();
            if (Hold != null) await Hold.Task;
        }

        public string Token(int mail) => Uri.UnescapeDataString(Regex.Match(Sent[mail].Text, @"token=(\S+)").Groups[1].Value);
    }

    private readonly FakeMail _mail = new();
    private readonly ServiceProvider _sp = db.Services();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _sp.DisposeAsync();

    private async Task Run(Func<PasswordResetService, Task> work)
    {
        await using var ctx = db.Open();
        await work(ActivatorUtilities.CreateInstance<PasswordResetService>(_sp, ctx, _mail));
    }

    private Task RequestAsync(AppUser user) => Run(s => s.RequestResetAsync(user.Email));
    private Task ResetAsync(string token) => Run(s => s.ResetPasswordAsync(token, NewPassword));
    private Task RefusedAsync(string token) => Assert.ThrowsAsync<UnauthorizedAccessException>(() => ResetAsync(token));

    /// <summary>Alle bisherigen Links dieses Kontos älter machen.</summary>
    private async Task AgeAsync(AppUser user, TimeSpan by)
    {
        await using var ctx = db.Open();
        foreach (var t in await ctx.PasswordResetTokens.Where(t => t.UserId == user.Id).ToListAsync())
            (t.CreatedAt, t.ExpiresAt) = (t.CreatedAt - by, t.ExpiresAt - by);
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task TheLinkWorksOnce_AndEndsAllSessions()
    {
        var user = await db.AddAccountAsync();
        await RequestAsync(user);
        Assert.Equal(user.Email, Assert.Single(_mail.Sent).To);
        await ResetAsync(_mail.Token(0));

        var after = await db.AccountAsync(user.Id);
        Assert.True(AuthService.VerifyPassword(after, NewPassword));
        Assert.False(AuthService.VerifyPassword(after, TestDb.Password));
        Assert.NotEqual(user.SecurityStamp, after.SecurityStamp);
        await RefusedAsync(_mail.Token(0));
        await RefusedAsync("made-up");
        await using var ctx = db.Open();
        Assert.False(await ctx.PasswordResetTokens.AnyAsync(t => t.TokenHash == _mail.Token(0)));
    }

    [Fact]
    public async Task AnExpiredLink_IsRefused()
    {
        var user = await db.AddAccountAsync();
        await RequestAsync(user);
        await AgeAsync(user, PasswordResetService.TokenTtl + TimeSpan.FromMinutes(1));
        await RefusedAsync(_mail.Token(0));
    }

    [Fact]
    public async Task UnknownDeletedAndPlaceholderAddresses_GetNoMail()
    {
        await Run(s => s.RequestResetAsync("nobody@t.local"));
        await RequestAsync(await db.AddAccountAsync(u => u.DeletedAt = DateTime.UtcNow));
        await RequestAsync(await db.AddAccountAsync(u => u.Email = $"rookhub-{u.Username}@rct.invalid"));
        Assert.Empty(_mail.Sent);
    }

    [Fact]
    public async Task RequestsDuringTheDelivery_SendNoSecondMail()
    {
        var user = await db.AddAccountAsync();
        _mail.Hold = new();
        var first = RequestAsync(user);
        await _mail.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var others = Task.WhenAll(RequestAsync(user), RequestAsync(user));
        await Task.WhenAny(others, Task.Delay(TimeSpan.FromSeconds(3)));
        _mail.Hold.SetResult();
        await Task.WhenAll(first, others);
        Assert.Single(_mail.Sent);

        await RequestAsync(user);                       // danach gilt der Mindestabstand
        Assert.Single(_mail.Sent);
        await ResetAsync(_mail.Token(0));
    }

    [Fact]
    public async Task AFailedDelivery_AllowsTheNextRequestAtOnce_AndKeepsTheEarlierLink()
    {
        var user = await db.AddAccountAsync();
        await RequestAsync(user);
        await AgeAsync(user, PasswordResetService.RequestCooldown + TimeSpan.FromMinutes(1));
        _mail.Down = true;
        await RequestAsync(user);
        _mail.Down = false;
        await RequestAsync(user);
        Assert.Equal(2, _mail.Sent.Count);
        await ResetAsync(_mail.Token(0));
    }

    [Fact]
    public async Task ALaterRequest_LeavesTheEarlierLinkValid_UsingOneEndsBoth()
    {
        var user = await db.AddAccountAsync();
        await RequestAsync(user);
        await AgeAsync(user, PasswordResetService.RequestCooldown + TimeSpan.FromMinutes(1));
        await RequestAsync(user);                       // kann auch ein Fremder ausgelöst haben
        Assert.Equal(2, _mail.Sent.Count);
        await ResetAsync(_mail.Token(0));
        await RefusedAsync(_mail.Token(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingPasswordOrEmailInTheProfile_EndsOpenLinks(bool email)
    {
        var user = await db.AddAccountAsync();
        await RequestAsync(user);
        using (var scope = _sp.CreateScope())
        {
            if (email) await scope.ServiceProvider.GetRequiredService<ProfileService>()
                .UpdateAsync(user.Id, new() { Email = "n" + user.Email, CurrentPassword = TestDb.Password });
            else await scope.ServiceProvider.GetRequiredService<AuthService>()
                .ChangePasswordAsync(user.Id, new() { CurrentPassword = TestDb.Password, NewPassword = "changed in the profile" });
        }
        await RefusedAsync(_mail.Token(0));
    }
}
