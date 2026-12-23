using System.Security.Cryptography;
using System.Text;
using MailKit;
using MimeKit;

namespace MatPaper.Services;

/// <summary>A file in a mail that an import takes: its name, its part and the message it is in (the mail itself or one attached to it).</summary>
public sealed record MailFile(string Name, MimeEntity Part, MimeMessage Message);

/// <summary>
/// What an import finds in a mail: the files, also the ones a mail program shows inside the text instead of below it, and the mails that were forwarded as
/// attachments with everything in them; and what the mail tells about its files (<see cref="DocumentSource"/>). Pure: a <see cref="MimeMessage"/> is enough.
/// </summary>
public static class MailReader
{
    /// <summary>A mail in a mail in a mail is opened, the next one is not.</summary>
    private const int MaxDepth = 3;

    private const int MaxAddresses = 50;

    /// <summary>Where servers note which address a mail was really delivered to: To shows none for a blind copy, and the list's for a mailing list.</summary>
    private static readonly string[] DeliveryHeaders = ["Delivered-To", "X-Original-To", "Envelope-To", "X-Envelope-To"];

    /// <summary>The mail and the ones attached to it. The report of a mail that could not be delivered has the user's own mail in it, which is not opened.</summary>
    public static IEnumerable<MimeMessage> Messages(MimeMessage mail)
    {
        return Open(mail, 1);

        static IEnumerable<MimeMessage> Open(MimeMessage message, int depth)
        {
            yield return message;
            if (depth >= MaxDepth || message.Body is MultipartReport)
            {
                yield break;
            }

            foreach (var inner in message.BodyParts.OfType<MessagePart>().Select(p => p.Message).OfType<MimeMessage>().SelectMany(m => Open(m, depth + 1)))
            {
                yield return inner;
            }
        }
    }

    /// <summary>The files of the types <paramref name="extensions"/> in the mail and in the mails attached to it.</summary>
    public static IEnumerable<MailFile> Files(MimeMessage mail, IReadOnlyCollection<string> extensions)
    {
        foreach (var message in Messages(mail))
        {
            foreach (var part in message.BodyParts)
            {
                var name = FileName(part.ContentDisposition?.FileName ?? part.ContentType.Name, part.ContentType, message.Subject);
                if (IsWanted(name, extensions) && !IsPartOfTheText(part, message))
                {
                    yield return new MailFile(name!, part, message);
                }
            }
        }
    }

    /// <summary>The names of the files an import would find, told from the structure of a mail alone (the preview does not download it).</summary>
    public static IEnumerable<string> FileNames(BodyPart? structure, IReadOnlyCollection<string> extensions, string? subject, int depth = 1)
    {
        switch (structure)
        {
            case BodyPartMultipart many:
                var below = many.ContentType.IsMimeType("multipart", "report") ? MaxDepth : depth;
                return many.BodyParts.SelectMany(p => FileNames(p, extensions, subject, below));
            case BodyPartMessage attached when depth < MaxDepth:
                return Own(attached).Concat(FileNames(attached.Body, extensions, attached.Envelope?.Subject, depth + 1));
            case BodyPartBasic part:
                return Own(part);
            default:
                return [];
        }

        // without the text it cannot be told whether it shows the picture: one with an id is made to be shown there
        IEnumerable<string> Own(BodyPartBasic part)
            => FileName(part.FileName, part.ContentType, subject) is { } name && IsWanted(name, extensions)
               && !(part.ContentType.IsMimeType("image", "*") && !part.IsAttachment && part.ContentId is not null)
                ? [name]
                : [];
    }

    /// <summary>
    /// Where the files of <paramref name="message"/> come from: the <paramref name="mail"/> itself, or one attached to it. That one went to somebody before it
    /// was forwarded to the archive, and it is that address that counts; the outer mail only completes what it does not say.
    /// </summary>
    /// <param name="mailbox">The sign-in of the mailbox, which often is its address.</param>
    public static DocumentSource SourceOf(MimeMessage message, MimeMessage mail, string? mailbox)
    {
        var outer = SourceOf(mail, mailbox);
        if (ReferenceEquals(message, mail))
        {
            return outer;
        }

        var own = SourceOf(message, mailbox: null);
        return new DocumentSource(own.From ?? outer.From, own.To ?? outer.To, own.Subject ?? outer.Subject, own.DateUtc ?? outer.DateUtc);
    }

    private static DocumentSource SourceOf(MimeMessage message, string? mailbox)
    {
        var to = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Select(m => m.Address)
            .Concat(message.Headers.Where(h => DeliveryHeaders.Contains(h.Field, StringComparer.OrdinalIgnoreCase)).Select(h => h.Value.Trim(' ', '<', '>')))
            .Append(mailbox?.Trim())
            .Where(a => a is not null && a.Contains('@'))
            .Select(a => TextCleaner.Clean(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxAddresses);
        return new DocumentSource(
            From: OrNull(message.From.ToString()),
            To: OrNull(string.Join(", ", to)),
            Subject: OrNull(message.Subject),
            DateUtc: message.Date == default ? null : message.Date.UtcDateTime);
    }

    /// <summary>
    /// What tells one mail from another, to know the PDF made of its text again: rendering it a second time gives other bytes. The id alone would do, but some
    /// senders give every mail the same.
    /// </summary>
    public static string ContentHash(MimeMessage message, string body)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"mail:{message.MessageId ?? message.Date.UtcDateTime.ToString("O") + message.From}\n{message.Subject}\n{body}")));

    /// <summary>A subject as the name of a file: without the signs a file name cannot have, and not endless.</summary>
    public static string SafeFileName(string name)
    {
        var cleaned = new string(name.Select(c => Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "E-Mail" : cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    private static string? OrNull(string? text) => TextCleaner.Clean(text, 1000).Trim() is { Length: > 0 } value ? value : null;

    private static bool IsWanted(string? name, IReadOnlyCollection<string> extensions)
        => Path.GetExtension(name) is { Length: > 0 } extension && extensions.Contains(extension.ToLowerInvariant());

    /// <summary>The name of a part; a PDF that has none (some invoicing programs) is named like its mail.</summary>
    private static string? FileName(string? name, ContentType type, string? subject)
        => TextCleaner.Clean(name).Trim() is { Length: > 0 } given ? given
            : type.IsMimeType("application", "pdf") ? SafeFileName(subject ?? string.Empty) + ".pdf"
            : null;

    /// <summary>A picture the text of the mail shows: the logo in a signature, not a photo of a receipt.</summary>
    private static bool IsPartOfTheText(MimeEntity part, MimeMessage message)
        => part.ContentType.IsMimeType("image", "*") && !part.IsAttachment && part.ContentId is { Length: > 0 } id
           && (message.HtmlBody?.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase) ?? false);
}
