using System.Text.RegularExpressions;
using Rct.Api.Services;

namespace Rct.Api.Tests;

/// <summary>Mailversand, der sich alles merkt.</summary>
public sealed class FakeMail : IEmailSender
{
    public readonly List<(string To, string Text)> Sent = [];
    public bool Down;
    /// <summary>Hält den Versand an, bis der Test ihn freigibt.</summary>
    public TaskCompletionSource? Hold;
    /// <summary>Der erste Versand hat begonnen (auch einer, der scheitert).</summary>
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsEnabled { get; init; } = true;

    public async Task SendAsync(string toEmail, string subject, string htmlBody, string textBody, CancellationToken ct = default)
    {
        if (!Down) lock (Sent) Sent.Add((toEmail, textBody));
        Started.TrySetResult();
        if (Down) throw new IOException("smtp down");
        if (Hold != null) await Hold.Task;
    }

    public string Token(int mail) => Uri.UnescapeDataString(Regex.Match(Sent[mail].Text, @"token=(\S+)").Groups[1].Value);
}
