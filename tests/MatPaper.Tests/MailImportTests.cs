using System.IO.Compression;
using System.Text;
using MailKit;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MatPaper.Tests;

/// <summary>
/// What an import makes of a mail (fed to it as a <see cref="MimeMessage"/>; the run over a mailbox has <see cref="TinyMailbox"/>) and of the files of a folder: which files it finds, what they
/// get from the rule, where they say they come from, and whether the mail counts as dealt with.
/// </summary>
public sealed class MailImportTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string Mailbox = "archiv@example.com";

    private static readonly DateTimeOffset Sent = new(2026, 2, 1, 9, 30, 0, TimeSpan.FromHours(1));

    // ---------------------------------------------------------------- building mails and rules

    private static byte[] Pdf(string text) => TestPages.Pdf([new TextAt(text, 20, 100)]);

    private static MimePart Part(string type, byte[] content, string? name = null, string? disposition = ContentDisposition.Attachment)
        => new(ContentType.Parse(type))
        {
            Content = new MimeContent(new MemoryStream(content)),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentDisposition = disposition is null ? null : new ContentDisposition(disposition) { FileName = name },
        };

    private static MimeMessage Mail(string subject, string? html, params MimeEntity[] parts)
    {
        var mail = new MimeMessage { Subject = subject, Date = Sent, MessageId = Guid.NewGuid().ToString("N") + "@firma-a.example" };
        mail.From.Add(new MailboxAddress("Firma A GmbH", "rechnung@firma-a.example"));
        mail.To.Add(new MailboxAddress("Max Mustermann", "max@example.com"));
        var body = new Multipart("mixed");
        if (html is not null) { body.Add(new TextPart("html") { Text = html }); }
        foreach (var part in parts) { body.Add(part); }
        mail.Body = body;
        return mail;
    }

    private static byte[] Zip(params (string Path, byte[] Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(content);
            }
        }

        return stream.ToArray();
    }

    private async Task<long> AddAsync<T>(T entity) where T : BaseEntity
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        entity.CreateDate = entity.UpdateDate = DateTime.UtcNow;
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    private async Task<ImportTask> RuleAsync(ImportTaskType type, object settings)
    {
        var rule = new ImportTask { Name = "Regel " + Guid.NewGuid().ToString("N")[..6], Type = type, IsEnabled = true, SettingsJson = TaskSettingsJson.Write(settings) };
        await AddAsync(rule);
        return rule;
    }

    private async Task<(int Created, MailOutcome Outcome, string Log)> ImportAsync(ImportTask rule, MimeMessage mail)
    {
        using var scope = site.Services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<ImportRunner>();
        var log = new StringBuilder();

        // as it comes from the server: written and read again
        using var stream = new MemoryStream();
        await mail.WriteToAsync(stream);
        stream.Position = 0;
        var (created, outcome) = await runner.ImportMessageAsync(
            await MimeMessage.LoadAsync(stream), TaskSettingsJson.Read<MailImportSettings>(rule.SettingsJson),
            await runner.ResolveTargetAsync(rule, CancellationToken.None), Mailbox, log, CancellationToken.None);
        return (created, outcome, log.ToString());
    }

    private async Task<List<Document>> DocumentsAsync(ImportTask rule)
    {
        using var scope = site.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.AsNoTracking().Include(d => d.DocumentTags)
            .Where(d => d.ImportTaskId == rule.Id).OrderBy(d => d.Id).ToListAsync();
    }

    // ---------------------------------------------------------------- mails

    [DbFact]
    public async Task What_the_rule_says_reaches_every_document_of_a_mail()
    {
        var recipient = await AddAsync(new Recipient { Name = "Max Mustermann privat", UpdateState = UpdateState.Created });
        var correspondent = await AddAsync(new Correspondent { Name = "Firma A", UpdateState = UpdateState.Created });
        var type = await AddAsync(new DocumentType { Name = "Mailrechnung", UpdateState = UpdateState.Created });
        var project = await AddAsync(new Project { Name = "Haus", UpdateState = UpdateState.Created });
        var tag = await AddAsync(new Tag { Name = "per Mail", UpdateState = UpdateState.Created });
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings
        {
            RecipientId = recipient, CorrespondentId = correspondent, DocumentTypeId = type, ProjectId = project, TagIds = [tag], ImportBodyAsPdf = true,
        });

        var mail = Mail("Ihre Rechnung 4711", "<p>Guten Tag, anbei die Rechnung.</p>", Part("application/pdf", Pdf("Rechnung 4711"), "4711.pdf"));
        mail.Cc.Add(new MailboxAddress("Buchhaltung", "buch@firma-b.example"));
        mail.Headers.Add("Delivered-To", "<sammel@example.com>");
        mail.Headers.Add("X-Original-To", "MAX@example.com");
        var (created, outcome, log) = await ImportAsync(rule, mail);
        Assert.True((2, MailOutcome.Done) == (created, outcome), log);

        var documents = await DocumentsAsync(rule);
        Assert.Equal(["4711", "Ihre Rechnung 4711"], documents.Select(d => d.Title));
        Assert.All(documents, d =>
        {
            Assert.Equal((recipient, correspondent, type, project), (d.RecipientId, d.CorrespondentId, d.DocumentTypeId, d.ProjectId));
            Assert.Equal([tag], d.DocumentTags.Select(t => t.TagId));
            Assert.Equal(DocumentOrigin.Mail, d.Origin);
            Assert.Equal("\"Firma A GmbH\" <rechnung@firma-a.example>", d.SourceFrom);
            Assert.Equal("max@example.com, buch@firma-b.example, sammel@example.com, archiv@example.com", d.SourceTo);
            Assert.Equal("Ihre Rechnung 4711", d.SourceSubject);
            Assert.Equal(Sent.UtcDateTime, d.SourceDateUtc);
            Assert.Null(d.StorageLocationId); // the rule chose none: that is for the recipient or the default to say
        });
    }

    [DbFact]
    public async Task A_tag_the_rule_got_later_reaches_the_documents_it_finds_again()
    {
        var own = await AddAsync(new Tag { Name = "eigenes", UpdateState = UpdateState.Created });
        var tag = await AddAsync(new Tag { Name = "Buchhaltung", UpdateState = UpdateState.Created });
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings { ImportBodyAsPdf = true });
        var mail = Mail("Rechnung 4713", "<p>Guten Tag, anbei die Rechnung 4713.</p>", Part("application/pdf", Pdf("Rechnung 4713"), "4713.pdf"));
        Assert.Equal((2, MailOutcome.Done), Short(await ImportAsync(rule, mail)));
        await AddAsync(new DocumentTag { DocumentId = (await DocumentsAsync(rule))[0].Id, TagId = own });

        rule.SettingsJson = TaskSettingsJson.Write(new MailImportSettings { ImportBodyAsPdf = true, TagIds = [tag] });
        var (created, outcome, log) = await ImportAsync(rule, mail);
        Assert.Equal((0, MailOutcome.Done), (created, outcome));
        Assert.Equal(2, log.Split("got the tags of the rule").Length - 1);
        var documents = await DocumentsAsync(rule);
        Assert.Equal([own, tag], documents[0].DocumentTags.Select(t => t.TagId).Order());
        Assert.Equal([tag], documents[1].DocumentTags.Select(t => t.TagId));
        Assert.All(documents, d => Assert.Equal(RecognitionSource.Import, RecognitionNotes.Of(d)[RecognitionField.Tag(tag)]?.Source));

        // a person takes it off again, and throws the other one away
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var refused = new RecognitionNotes();
            refused.Set(RecognitionField.Tag(tag), RecognitionNote.ByUser);
            var json = refused.ToJson();
            await db.Documents.Where(d => d.Id == documents[0].Id).ExecuteUpdateAsync(d => d.SetProperty(x => x.Recognition, json));
            await db.Documents.Where(d => d.Id == documents[1].Id).ExecuteUpdateAsync(d => d.SetProperty(x => x.UpdateState, UpdateState.Deleted));
            await db.DocumentTags.Where(t => t.TagId == tag).ExecuteDeleteAsync();
        }

        (created, outcome, log) = await ImportAsync(rule, mail);
        Assert.Equal((0, MailOutcome.Done), (created, outcome));
        Assert.DoesNotContain("got the tags", log);
        Assert.Equal([own], (await DocumentsAsync(rule)).SelectMany(d => d.DocumentTags).Select(t => t.TagId));
    }

    [DbFact]
    public async Task A_folder_gives_the_tags_of_its_rule_to_a_file_that_was_uploaded_before()
    {
        var tag = await AddAsync(new Tag { Name = "NAS", UpdateState = UpdateState.Created });
        var folder = Directory.CreateDirectory(Path.Combine(site.DataFolder, "eingang-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var file = Pdf("Vertrag " + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "vertrag.pdf"), file);
        var rule = await RuleAsync(ImportTaskType.Filesystem, new FilesystemImportSettings { SourcePath = folder, TagIds = [tag] });

        using var scope = site.Services.CreateScope();
        var services = scope.ServiceProvider;
        var runner = services.GetRequiredService<ImportRunner>();
        var owner = (await runner.ResolveTargetAsync(rule, CancellationToken.None)).OwnerId;
        var uploaded = await services.GetRequiredService<DocumentIngestService>()
            .IngestAsync(new MemoryStream(file), "scan.pdf", null, null, null, null, [], owner, CancellationToken.None);
        Assert.Equal(IngestStatus.Created, uploaded.Status);

        var report = await runner.RunAsync(rule, CancellationToken.None);
        Assert.True(report.Success, report.Log);
        Assert.Empty(await DocumentsAsync(rule));
        Assert.Equal([tag], await services.GetRequiredService<AppDbContext>().DocumentTags.Where(t => t.DocumentId == uploaded.DocumentId).Select(t => t.TagId).ToListAsync());
    }

    [DbFact]
    public async Task Files_inside_the_text_and_in_attached_mails_are_found_and_the_pictures_of_the_text_are_not()
    {
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings());
        var logo = Part("image/png", TestPages.Picture(90, 30), "logo.png", ContentDisposition.Inline);
        logo.ContentId = "logo@firma-a.example";
        var photo = Part("image/png", TestPages.Picture(300, 400), "beleg.png", ContentDisposition.Inline);
        photo.ContentId = "beleg@firma-a.example";

        var forwarded = Mail("Mietvertrag / Entwurf", "<p>Anbei</p>", Part("application/pdf", Pdf("Mietvertrag"), disposition: null)); // no name at all
        forwarded.To.Clear();
        forwarded.To.Add(new MailboxAddress("Erika Musterfrau", "erika@example.com"));
        var mail = Mail("WG: Unterlagen", "<p>Siehe unten <img src=\"cid:logo@firma-a.example\"></p>",
            logo, photo,
            Part("application/pdf", Pdf("Im Text gezeigt"), "inline.pdf", ContentDisposition.Inline), // Apple Mail
            Part("application/pdf", Pdf("Nur am Typ zu erkennen"), "x.dat"),
            new MessagePart("rfc822") { Message = forwarded });

        var (created, outcome, log) = await ImportAsync(rule, mail);
        Assert.True((3, MailOutcome.Done) == (created, outcome), log);
        var documents = await DocumentsAsync(rule);
        Assert.Equal(["beleg", "inline"], documents.Take(2).Select(d => d.Title));
        Assert.Equal(["max@example.com, archiv@example.com"], documents.Take(2).Select(d => d.SourceTo).Distinct());

        // the attached mail went to somebody else before it was forwarded to the archive
        Assert.StartsWith("Mietvertrag", documents[2].Title, StringComparison.Ordinal);
        Assert.Contains("Entwurf", documents[2].Title, StringComparison.Ordinal);
        Assert.Equal(("erika@example.com", "Mietvertrag / Entwurf"), (documents[2].SourceTo, documents[2].SourceSubject));
    }

    [DbFact]
    public async Task The_text_of_a_mail_is_imported_once()
    {
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings { ImportBodyAsPdf = true });
        var mail = Mail("Bestellung", "<p>Vielen Dank fuer die Bestellung 4711.</p>");
        Assert.Equal((1, MailOutcome.Done), Short(await ImportAsync(rule, mail)));
        await Task.Delay(1100); // the PDF made from it has the time in it
        Assert.Equal((0, MailOutcome.Done), Short(await ImportAsync(rule, mail)));

        // a shop that gives all its mails the same id
        ((TextPart)((Multipart)mail.Body!)[0]).Text = "<p>Vielen Dank fuer die Bestellung 4712.</p>";
        Assert.Equal((1, MailOutcome.Done), Short(await ImportAsync(rule, mail)));
    }

    [DbFact]
    public async Task A_mail_that_could_not_be_stored_is_not_dealt_with()
    {
        // the location points to a file where a folder should be: nothing can be stored in it
        var root = Path.Combine(site.DataFolder, "ablage-" + Guid.NewGuid().ToString("N")[..6]);
        await File.WriteAllTextAsync(root, "kein Ordner");
        var location = await AddAsync(new StorageLocation { Name = "Weg", Kind = StorageKind.Local, RootPath = root, PathTemplate = "{Recipient}/{Title}{Ext}", UpdateState = UpdateState.Created });
        var recipient = await AddAsync(new Recipient { Name = "Firma B", UpdateState = UpdateState.Created });
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings
        {
            SkipInbox = true, StorageLocationId = location, RecipientId = recipient, ImportBodyAsPdf = true, PostAction = "delete",
        });
        var mail = Mail("Police", "<p>Ihre Police</p>", Part("application/pdf", Pdf("Police B-1"), "police.pdf"));

        var (created, outcome, log) = await ImportAsync(rule, mail);
        Assert.True((0, MailOutcome.NotStored) == (created, outcome), log);
        Assert.Empty(await DocumentsAsync(rule));

        // the share is back: the next run brings everything
        File.Delete(root);
        (created, outcome, log) = await ImportAsync(rule, mail);
        Assert.True((2, MailOutcome.Done) == (created, outcome), log);
        Assert.True(File.Exists(Path.Combine(root, "Firma B", "police.pdf")), string.Join(", ", (await DocumentsAsync(rule)).Select(d => d.RelativePath)));
        Assert.NotNull(RecognitionNotes.Of((await DocumentsAsync(rule))[0])[RecognitionField.Location]); // chosen by the rule, so nothing moves it
    }

    [DbFact]
    public async Task A_damaged_archive_leaves_the_mail_alone_but_not_the_other_files()
    {
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings());
        var (created, outcome, log) = await ImportAsync(rule, Mail("Unterlagen", null,
            Part("application/zip", "kein Archiv"u8.ToArray(), "kaputt.zip"),
            Part("application/zip", Zip(("Firma A/2025/brief.pdf", Pdf("Brief im Archiv")), ("liesmich.docx", [1, 2, 3])), "scans.zip")));
        Assert.True((1, MailOutcome.Unreadable) == (created, outcome), log);
        var document = Assert.Single(await DocumentsAsync(rule));
        Assert.Equal(("brief", "scans.zip/Firma A/2025", "Unterlagen"), (document.Title, document.SourcePath, document.SourceSubject));
    }

    [DbFact]
    public async Task A_document_that_cannot_be_saved_does_not_stop_the_ones_after_it()
    {
        using var scope = site.Services.CreateScope();
        var ingest = scope.ServiceProvider.GetRequiredService<DocumentIngestService>();
        Task<IngestResult> Ingest(string text, long? type)
            => ingest.IngestAsync(new MemoryStream(Pdf(text)), text + ".pdf", null, null, type, null, [], null, CancellationToken.None);
        await Assert.ThrowsAsync<DbUpdateException>(() => Ingest("Kaputt", 999_999)); // there is no such document type
        Assert.Equal(IngestStatus.Created, (await Ingest("Danach", null)).Status);
    }

    [Fact]
    public void A_mail_that_came_back_is_not_opened()
    {
        var mine = Mail("Kuendigung", null, Part("application/pdf", Pdf("Kuendigung"), "kuendigung.pdf"));
        var bounce = Mail("Undelivered Mail Returned to Sender", null);
        bounce.Body = new MultipartReport("delivery-status") { new TextPart("plain") { Text = "Sorry" }, new MessagePart("rfc822") { Message = mine } };
        Assert.Empty(MailReader.Files(bounce, [".pdf"]));
        Assert.Single(MailReader.Files(mine, [".pdf"]));
    }

    [Fact]
    public void The_preview_finds_the_same_files_without_downloading_the_mail()
    {
        static BodyPart Structure(MimeEntity entity)
        {
            switch (entity)
            {
                case Multipart many:
                    var multipart = new BodyPartMultipart(many.ContentType, "1");
                    foreach (var part in many) { multipart.BodyParts.Add(Structure(part)); }
                    return multipart;
                case MessagePart { Message: { } message }:
                    return new BodyPartMessage(entity.ContentType, "1") { Envelope = new Envelope { Subject = message.Subject }, Body = Structure(message.Body!) };
                default:
                    return new BodyPartBasic(entity.ContentType, "1") { ContentDisposition = entity.ContentDisposition, ContentId = entity.ContentId };
            }
        }

        var logo = Part("image/png", TestPages.Picture(90, 30), "logo.png", ContentDisposition.Inline);
        logo.ContentId = "logo@firma-a.example";
        var mail = Mail("Unterlagen", "<img src=\"cid:logo@firma-a.example\">", logo,
            Part("application/pdf", Pdf("a"), "inline.pdf", ContentDisposition.Inline),
            Part("application/pdf", Pdf("b"), "b.docx"),
            new MessagePart("rfc822") { Message = Mail("Vertrag", null, Part("application/pdf", Pdf("c"), disposition: null)) });
        Assert.Equal(["inline.pdf", "Vertrag.pdf"], MailReader.Files(mail, [".pdf", ".png"]).Select(f => f.Name));
        Assert.Equal(["inline.pdf", "Vertrag.pdf"], MailReader.FileNames(Structure(mail.Body!), [".pdf", ".png"], mail.Subject));
    }

    [Fact]
    public void The_position_of_a_mailbox_remembers_what_to_try_again()
    {
        var old = ImportSync.Load(new ImportTask { SyncState = "{\"UidValidity\":1,\"LastUid\":7,\"Seen\":[]}" });
        Assert.Equal((7, 0), (old.LastUid, old.Retry.Count));
        old.Retry.Add(5);
        Assert.Equal([5u], ImportSync.Load(new ImportTask { SyncState = System.Text.Json.JsonSerializer.Serialize(old) }).Retry);
    }

    [DbFact]
    public async Task A_run_deletes_only_what_it_has_stored_and_tries_the_rest_again()
    {
        var root = Path.Combine(site.DataFolder, "ablage-" + Guid.NewGuid().ToString("N")[..6]);
        var location = await AddAsync(new StorageLocation { Name = "Mal da", Kind = StorageKind.Local, RootPath = root, PathTemplate = "{Title}{Ext}", UpdateState = UpdateState.Created });
        using var mailbox = new TinyMailbox(
            Mail("Eins", null, Part("application/pdf", Pdf("Eins"), "eins.pdf")),
            Mail("Zwei", null, Part("application/zip", "kein Archiv"u8.ToArray(), "zwei.zip")));
        string secret;
        using (var scope = site.Services.CreateScope()) { secret = scope.ServiceProvider.GetRequiredService<SecretProtector>().Protect("geheim"); }
        var rule = await RuleAsync(ImportTaskType.Imap, new MailImportSettings
        {
            Host = "127.0.0.1", Port = mailbox.Port, UseSsl = false, Username = Mailbox, ProtectedPassword = secret,
            SkipInbox = true, StorageLocationId = location, PostAction = "markseen,delete",
        });

        // nothing can be stored, and one of the two could not be read anyway
        await File.WriteAllTextAsync(root, "kein Ordner");
        var log = await RunAsync(rule, 0);
        Assert.True(mailbox.Flags.Count == 0, log);
        Assert.Equal([1, 2], mailbox.Fetched);

        // the location is back: the first is tried again, the damaged one is not even fetched, the new one comes for the first time
        File.Delete(root);
        mailbox.Add(Mail("Drei", null, Part("application/pdf", Pdf("Drei"), "drei.pdf")));
        log = await RunAsync(rule, 2);
        Assert.True(mailbox.Fetched is [1, 2, 1, 3], log);
        Assert.True(mailbox.Uids.SequenceEqual([2]), log); // only the damaged one stays, unread
        Assert.False(mailbox.Flags.ContainsKey(2));

        // and now there is nothing left to do
        await RunAsync(rule, 0);
        Assert.Equal(4, mailbox.Fetched.Count);
        Assert.Equal(["eins", "drei"], (await DocumentsAsync(rule)).Select(d => d.Title));
    }

    private async Task<string> RunAsync(ImportTask rule, int expected)
    {
        using var scope = site.Services.CreateScope();
        var current = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ImportTasks.AsNoTracking().SingleAsync(t => t.Id == rule.Id);
        var report = await scope.ServiceProvider.GetRequiredService<ImportRunner>().RunAsync(current, CancellationToken.None);
        Assert.True(report.Success && report.ItemsProcessed == expected, report.Log);
        return report.Log;
    }

    // ---------------------------------------------------------------- folders

    [DbFact]
    public async Task A_file_says_in_which_folder_it_lay()
    {
        var folder = Path.Combine(site.DataFolder, "eingang-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(folder, "Firma A", "2025"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "oben.pdf"), Pdf("Oben"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "Firma A", "2025", "tief.pdf"), Pdf("Tief"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "Firma A", "scans.zip"), Zip(("Januar/scan.pdf", Pdf("Scan")), ("flach.pdf", Pdf("Flach"))));
        var gone = await AddAsync(new Recipient { Name = "Geloescht", UpdateState = UpdateState.Deleted });
        var rule = await RuleAsync(ImportTaskType.Filesystem, new FilesystemImportSettings { SourcePath = folder, Recursive = true, RecipientId = gone });

        using (var scope = site.Services.CreateScope())
        {
            var report = await scope.ServiceProvider.GetRequiredService<ImportRunner>().RunAsync(rule, CancellationToken.None);
            Assert.True(report is { Success: true, ItemsProcessed: 4 }, report.Log);
        }

        var documents = (await DocumentsAsync(rule)).ToDictionary(d => d.Title);
        Assert.Null(documents["oben"].SourcePath);
        Assert.Equal("Firma A/2025", documents["tief"].SourcePath);
        Assert.Equal("Firma A/scans.zip/Januar", documents["scan"].SourcePath);
        Assert.Equal("Firma A/scans.zip", documents["flach"].SourcePath);
        Assert.All(documents.Values, d => Assert.Null(d.RecipientId)); // deleted since the rule was made
    }

    [Fact]
    public void A_rule_without_a_recipient_takes_the_one_of_its_group()
    {
        var group = new ImportGroup { RecipientId = 7 };
        long? Effective(long? own) => TaskSettingsJson.Read<MailImportSettings>(ImportGroupDefaults.Effective(
            new ImportTask { Type = ImportTaskType.Imap, SettingsJson = TaskSettingsJson.Write(new MailImportSettings { RecipientId = own }) }, group).SettingsJson).RecipientId;
        Assert.Equal(7, Effective(null));
        Assert.Equal(3, Effective(3));
    }

    private static (int, MailOutcome) Short((int Created, MailOutcome Outcome, string Log) result) => (result.Created, result.Outcome);
}
