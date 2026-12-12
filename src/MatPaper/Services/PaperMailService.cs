using MailKit.Net.Smtp;
using MailKit.Security;
using MatPaper.Configuration;
using MatPlatform;
using MimeKit;

namespace MatPaper.Services;

/// <summary>The way a mail of MatPaper goes now (MatDesign docs/CLOUD.md section 3 for a Mat app: MatSMTP when it is bound, else MatCloud).</summary>
public enum PaperMailWay
{
    /// <summary>Neither is there: MatPaper sends no mail.</summary>
    None,

    /// <summary>MatSMTP, bound by a broker (the <c>MATSMTP_*</c> variables).</summary>
    MatSmtp,

    /// <summary>MatCloud, connected under System › App connections.</summary>
    MatCloud,
}

/// <summary>A file of a mail.</summary>
public sealed record PaperMailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>A mail of MatPaper: documents to the tax advisor (or anyone else).</summary>
public sealed record PaperMail(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Text, IReadOnlyList<PaperMailAttachment> Attachments, string? ReplyTo);

/// <summary>A mail that did not go out; the message is for the person.</summary>
public sealed class PaperMailException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Sends the mails of MatPaper (documents to the tax advisor) through MatSMTP when a broker bound it, else through MatCloud (MatPlatform's <see cref="MatCloudConnection"/>,
/// from the cloud's sender address with MatPaper's sender name, replies to the person). MatPaper has no SMTP settings of its own.
/// </summary>
public sealed class PaperMailService(MatSmtpSettings smtp, MatCloudConnection cloud, AppConfig config, ILogger<PaperMailService> logger)
{
    /// <summary>At most this much in one mail (MatCloud takes 20 MB including the texts; the encoding adds a third).</summary>
    public const long MaxAttachmentBytes = 14L * 1024 * 1024;

    public PaperMailWay Way => WayOf(smtp.IsConfigured, cloud.IsConnected);

    public static PaperMailWay WayOf(bool matSmtp, bool cloudConnected) => matSmtp ? PaperMailWay.MatSmtp : cloudConnected ? PaperMailWay.MatCloud : PaperMailWay.None;

    public string SenderName => string.IsNullOrWhiteSpace(config.Mail?.SenderName) ? "MatPaper" : config.Mail!.SenderName!.Trim();

    public async Task SendAsync(PaperMail mail, CancellationToken ct)
    {
        if (mail.To.Count == 0)
        {
            throw new PaperMailException("No recipient.");
        }

        if (mail.Attachments.Sum(a => (long)a.Content.Length) > MaxAttachmentBytes)
        {
            throw new PaperMailException("The files are too large for one mail.");
        }

        var replyTo = string.IsNullOrWhiteSpace(config.Mail?.ReplyTo) ? mail.ReplyTo : config.Mail!.ReplyTo;
        switch (Way)
        {
            case PaperMailWay.MatSmtp:
                await SendSmtpAsync(mail, replyTo, ct);
                break;
            case PaperMailWay.MatCloud:
                try
                {
                    await cloud.SendMailAsync(new MatCloudMail
                    {
                        To = mail.To,
                        Cc = mail.Cc.Count > 0 ? mail.Cc : null,
                        Subject = mail.Subject,
                        Text = mail.Text,
                        SenderName = SenderName,
                        ReplyTo = string.IsNullOrWhiteSpace(replyTo) ? null : replyTo,
                        Attachments = [.. mail.Attachments.Select(a => new MatCloudMailAttachment(a.FileName, a.ContentType, a.Content))],
                    }, ct);
                }
                catch (MatCloudException ex)
                {
                    throw new PaperMailException(ex.Message, ex);
                }

                break;
            default:
                throw new PaperMailException("MatPaper sends no mail: connect MatCloud (System › App connections).");
        }
    }

    private async Task SendSmtpAsync(PaperMail mail, string? replyTo, CancellationToken ct)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(SenderName, smtp.FromAddress ?? "matpaper@localhost"));
        foreach (var to in mail.To)
        {
            message.To.Add(MailboxAddress.Parse(to));
        }

        foreach (var cc in mail.Cc)
        {
            message.Cc.Add(MailboxAddress.Parse(cc));
        }

        if (!string.IsNullOrWhiteSpace(replyTo))
        {
            message.ReplyTo.Add(MailboxAddress.Parse(replyTo));
        }

        message.Subject = mail.Subject;
        var body = new BodyBuilder { TextBody = mail.Text };
        foreach (var a in mail.Attachments)
        {
            body.Attachments.Add(a.FileName, a.Content, ContentType.Parse(a.ContentType));
        }

        message.Body = body.ToMessageBody();
        try
        {
            using var client = new SmtpClient { Timeout = 30_000 };
            var security = smtp.UseTls ? SecureSocketOptions.SslOnConnect : smtp.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;
            await client.ConnectAsync(smtp.Host!, smtp.Port, security, ct);
            if (smtp.HasCredentials)
            {
                await client.AuthenticateAsync(smtp.Username!, smtp.Password ?? string.Empty, ct);
            }

            await client.SendAsync(message, ct);
            await client.DisconnectAsync(true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A mail through MatSMTP failed.");
            throw new PaperMailException("MatSMTP did not take the mail: " + ex.Message, ex);
        }
    }
}

/// <summary>Mail addresses as a person types them: one, or several separated by commas or semicolons.</summary>
public static class PaperMailAddresses
{
    public static IReadOnlyList<string> Split(string? text)
        => (text ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool IsValid(string address)
        => address.Contains('@') && !address.Any(char.IsWhiteSpace) && MailboxAddress.TryParse(address, out var parsed) && parsed.Address == address;
}
