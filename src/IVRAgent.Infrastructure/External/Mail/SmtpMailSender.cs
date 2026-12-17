using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;

namespace IVRAgent.Infrastructure.External.Mail;

// Plain SMTP with TLS: what both client applications' mail services speak
public sealed class SmtpMailSender : IMailSender
{
    public async Task<string?> SendAsync(MailAccount account, MailMessageToSend message, CancellationToken ct)
    {
        try
        {
            using var mail = Compose(account, message);
            using var smtp = new SmtpClient(account.Host, account.Port)
            {
                EnableSsl = true,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(account.User.Length > 0 ? account.User : account.From, account.Password),
            };
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            await smtp.SendMailAsync(mail, limit.Token);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ex.Message;
        }
    }

    // the mail as it is sent: the plain text, the laid-out copy with its logo inside when there is one, and the file
    public static MailMessage Compose(MailAccount account, MailMessageToSend message)
    {
        var mail = new MailMessage
        {
            From = new MailAddress(account.From, account.FromName.Length > 0 ? account.FromName : account.From),
            Subject = message.Subject,
            SubjectEncoding = Encoding.UTF8,
            Body = message.Body,
            BodyEncoding = Encoding.UTF8,
        };
        mail.To.Add(message.To);
        if (message.Html is not null)
        {
            var page = AlternateView.CreateAlternateViewFromString(message.Html, Encoding.UTF8, MediaTypeNames.Text.Html);
            if (message.Logo is not null)
                page.LinkedResources.Add(new LinkedResource(new MemoryStream(message.Logo), "image/png") { ContentId = "logo", TransferEncoding = TransferEncoding.Base64 });
            mail.AlternateViews.Add(page);
        }
        if (message.File.Length > 0)
            mail.Attachments.Add(new Attachment(new MemoryStream(message.File), message.FileName, "application/pdf"));
        return mail;
    }
}
