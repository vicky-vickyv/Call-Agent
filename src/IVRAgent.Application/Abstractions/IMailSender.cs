using IVRAgent.Application.Options;

namespace IVRAgent.Application.Abstractions;

public sealed record MailMessageToSend(string To, string Subject, string Body, string FileName, byte[] File, string? Html = null, byte[]? Logo = null);

// Sends one mail, with one file unless it is empty. To may hold several addresses, separated by commas. Returns null when the mail server took it, else what went wrong (never a password).
public interface IMailSender
{
    Task<string?> SendAsync(MailAccount account, MailMessageToSend message, CancellationToken ct);
}
