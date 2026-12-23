using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>
/// The inbox, the document page, the upload and the list as a browser gets them: for whom a document is, why a field has its value, and what becomes of both
/// when a person takes the document over - alone, with a selection, or saves it on its page. (What the scripts do with it, inbox.js and matpaper.js, is not
/// tested here; the forms work without them.)
/// </summary>
public sealed class InboxPageTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string Password = "Alice-Passw0rd!";

    private sealed record Seed(long Admin, long Alice, long Location, long Household, long Company, long Insurance, long Invoices, long Tax, long Phone, long House);

    private static Seed? _seed;

    /// <summary>A household whose presets are the tag "Versicherung" and the project "Haus", and a company with the tag "Rechnungen A".</summary>
    private async Task<Seed> SeedAsync()
    {
        if (_seed is not null) { return _seed; }

        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var alice = await scope.ServiceProvider.GetRequiredService<SignInService>().CreateUserAsync("alice", "Alice", null, Password, "User", isActive: true, actingUserId: null);
        var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);

        var location = Stamp(new StorageLocation { Name = "Archiv", Kind = StorageKind.Local, RootPath = Path.Combine(site.DataFolder, "archiv"), PathTemplate = "{Recipient}/{Title}{Ext}", IsDefault = true });
        var (insurance, invoices, tax) = (Stamp(new Tag { Name = "Versicherung" }), Stamp(new Tag { Name = "Rechnungen A" }), Stamp(new Tag { Name = "Steuer" }));
        var house = Stamp(new Project { Name = "Haus", IsCommon = true, OwnerId = admin.Id });
        var phone = Stamp(new Correspondent { Name = "Telefon Nord" });
        db.AddRange(location, insurance, invoices, tax, house, phone);
        await db.SaveChangesAsync();

        var household = Stamp(new Recipient { Name = "Max Mustermann", Kind = RecipientKind.Person, OtherNames = "Familie Mustermann", TagIds = insurance.Id.ToString(), ProjectId = house.Id });
        var company = Stamp(new Recipient { Name = "Firma A GmbH", Kind = RecipientKind.Company, TagIds = invoices.Id.ToString() });
        db.AddRange(household, company);
        await db.SaveChangesAsync();

        return _seed = new Seed(admin.Id, alice.Id, location.Id, household.Id, company.Id, insurance.Id, invoices.Id, tax.Id, phone.Id, house.Id);
    }

    [DbFact]
    public async Task A_row_offers_the_recipient_first_and_says_why_each_field_has_its_value()
    {
        var s = await SeedAsync();
        var example = await DocAsync(s.Admin, "Telefon Mai", d => d.ReviewState = ReviewState.Reviewed);
        var id = await DocAsync(s.Admin, "Telefon Juni", d =>
        {
            d.RecipientId = s.Household;
            d.CorrespondentId = s.Phone;
            d.DocumentDate = new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc);
            d.DocumentTags.Add(Stamp(new DocumentTag { TagId = s.Insurance }));
            Notes(d,
                (RecognitionField.Recipient, new() { Source = RecognitionSource.Marks, Kind = ReasonKind.CustomerNumber, Value = "4711-0815" }),
                (RecognitionField.Correspondent, new() { Source = RecognitionSource.Learned, Kind = ReasonKind.Similar, Count = 3, DocumentId = example, Identifiers = ["iban", "tax"], Unsure = true }),
                (RecognitionField.Date, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Label, Value = "Rechnungsdatum 05.06.2026" }),
                (RecognitionField.Tag(s.Insurance), new() { Source = RecognitionSource.Preset, RecipientId = s.Household }));
        });

        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var german = Card(await PageAsync(admin, "/Inbox"), id);
        Assert.True(german.IndexOf("name=\"RecipientId\"", StringComparison.Ordinal) < german.IndexOf("name=\"CorrespondentId\"", StringComparison.Ordinal));
        Assert.Contains("Kundennummer 4711-0815 gefunden", Reason(german, "RecipientId"));
        Assert.DoesNotContain("Bitte prüfen", Reason(german, "RecipientId"));
        Assert.Contains("Bitte prüfen: Wie bei 3 bestätigten Dokumenten (gleiche IBAN, Steuernummer), zum Beispiel", Reason(german, "CorrespondentId"));
        Assert.Contains($"/Documents/Edit?id={example}\"", german);
        Assert.Contains("Im Text: Rechnungsdatum 05.06.2026", Reason(german, "documentDate"));
        Assert.Contains("Versicherung: Vorauswahl von Max Mustermann", Reason(german, "TagIds"));

        // a value nobody recognised has no reason: the type of this document is empty, its project as well
        Assert.DoesNotContain("data-reason-for=\"DocumentTypeId\"", german);
        Assert.DoesNotContain("data-reason-for=\"ProjectId\"", german);

        // the state the script starts from: the tag came from the presets, the project is free for them
        Assert.Contains($"data-given-tags=\"{s.Insurance}\"", german);
        Assert.Contains("data-given-project=\"false\" data-kept-project=\"false\"", german);

        admin.Set(".AspNetCore.Culture", "c=en-US|uic=en-US");
        Assert.Contains("Please check: As with 3 confirmed documents (same IBAN, tax number), for example", Reason(Card(await PageAsync(admin, "/Inbox"), id), "CorrespondentId"));
    }

    [DbFact]
    public async Task The_title_of_a_learned_document_is_only_shown_to_somebody_who_may_open_it()
    {
        var s = await SeedAsync();
        var secret = await DocAsync(s.Admin, "Kündigung vertraulich", d => d.ReviewState = ReviewState.Reviewed);
        var id = await DocAsync(s.Alice, "Brief an Alice", d =>
        {
            d.CorrespondentId = s.Phone;
            Notes(d, (RecognitionField.Correspondent, new() { Source = RecognitionSource.Learned, Kind = ReasonKind.Similar, Count = 1, DocumentId = secret }));
        });

        var alice = await SignInAsync("alice", Password);
        foreach (var path in new[] { "/Inbox", $"/Documents/Edit?id={id}" })
        {
            var page = await PageAsync(alice, path);
            Assert.Contains("Wie bei einem bestätigten Dokument", page);
            Assert.DoesNotContain("Kündigung vertraulich", page);
            Assert.DoesNotContain($"Edit?id={secret}\"", page);
        }

        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        Assert.Contains("Kündigung vertraulich", Card(await PageAsync(admin, "/Inbox?AllOwners=true"), id));
    }

    [DbFact]
    public async Task Looking_at_the_inbox_changes_nothing()
    {
        var s = await SeedAsync();
        // the name of the correspondent stands in the text: the page used to fill the field when it was opened
        var id = await DocAsync(s.Admin, "Nur ansehen", d => d.OcrText = "Telefon Nord\nIhre Rechnung vom 05.06.2026");
        var before = await StateAsync(id);

        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        await PageAsync(admin, "/Inbox");
        await PageAsync(admin, $"/Documents/Edit?id={id}");
        await PageAsync(admin, $"/Inbox?handler=Row&id={id}");

        var after = await StateAsync(id);
        Assert.Null(after.CorrespondentId);
        Assert.Equal(before.UpdateDate, after.UpdateDate);
    }

    [DbFact]
    public async Task Taking_a_document_over_notes_what_was_changed_and_confirms_the_rest()
    {
        var s = await SeedAsync();
        var id = await DocAsync(s.Admin, "Beitrag 2026", d =>
        {
            d.RecipientId = s.Household;
            d.ProjectId = s.House;
            d.IsAutoFiled = true;
            d.DocumentTags.Add(Stamp(new DocumentTag { TagId = s.Insurance }));
            Notes(d,
                (RecognitionField.Recipient, new() { Source = RecognitionSource.Marks, Kind = ReasonKind.Address }),
                (RecognitionField.Project, new() { Source = RecognitionSource.Preset, RecipientId = s.Household }),
                (RecognitionField.Tag(s.Insurance), new() { Source = RecognitionSource.Preset, RecipientId = s.Household }));
        });

        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var form = Row(id, "Beitrag 2026", ("RecipientId", s.Household), ("ProjectId", s.House), ("CorrespondentId", s.Phone), ("TagIds", s.Tax));
        var answer = await FetchAsync(admin, "/Inbox?handler=Confirm", form);
        Assert.Equal("success", answer.GetProperty("tone").GetString());
        Assert.Equal("„Beitrag 2026“ in das Archiv übernommen", answer.GetProperty("text").GetString());
        Assert.Equal([id], answer.GetProperty("gone").EnumerateArray().Select(e => e.GetInt64()));

        var document = await StateAsync(id);
        var notes = RecognitionNotes.Of(document);
        Assert.Equal((ReviewState.Reviewed, false, s.Phone), (document.ReviewState, document.IsAutoFiled, document.CorrespondentId));
        Assert.Equal((RecognitionSource.Marks, true), (notes[RecognitionField.Recipient]!.Source, notes[RecognitionField.Recipient]!.Confirmed));
        Assert.Equal((RecognitionSource.Preset, true), (notes[RecognitionField.Project]!.Source, notes[RecognitionField.Project]!.Confirmed));
        Assert.Equal(RecognitionSource.User, notes[RecognitionField.Correspondent]!.Source);

        // the tag of the presets was taken off: it is gone and does not come back
        Assert.Equal([s.Tax], document.DocumentTags.Select(t => t.TagId));
        Assert.True(notes.IsTagRefused(s.Insurance, isOnDocument: false));
        Assert.Equal(RecognitionSource.User, notes[RecognitionField.Tag(s.Tax)]!.Source);
    }

    [DbFact]
    public async Task What_was_recognised_while_the_page_was_open_stays_where_the_person_left_the_field_alone()
    {
        var s = await SeedAsync();
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);

        foreach (var onItsPage in new[] { false, true })
        {
            var title = onItsPage ? "Scan0007" : "Scan0008";
            var id = onItsPage ? await StagedAsync(s.Admin, title, _ => { }) : await DocAsync(s.Admin, title);
            var editor = $"/Documents/Edit?id={id}&returnUrl=%2FInbox%3FSort%3Dtitle";
            var page = await PageAsync(admin, onItsPage ? editor : "/Inbox");
            var seen = Seen(onItsPage ? page : Card(page, id));

            // meanwhile, in the background
            await ChangeAsync(id, d =>
            {
                (d.Title, d.RecipientId, d.CorrespondentId, d.DocumentDate) = ("Rechnung 4711", s.Household, s.Phone, new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc));
                d.DocumentTags.Add(Stamp(new DocumentTag { TagId = s.Insurance }));
                Notes(d,
                    (RecognitionField.Title, new() { Source = RecognitionSource.Text }),
                    (RecognitionField.Recipient, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Address }),
                    (RecognitionField.Correspondent, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Name }),
                    (RecognitionField.Date, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Label }),
                    (RecognitionField.Tag(s.Insurance), new() { Source = RecognitionSource.Preset, RecipientId = s.Household }));
            });

            // the person entered a date and a tag, and takes the document over with the rest as it was drawn
            if (onItsPage)
            {
                var form = Edit(id, title, s.Location, page);
                (form["Seen"], form["Input.HasRecipient"], form["Input.DocumentDate"], form["SelectedTagIds"]) = (seen, "true", "2026-11-05", $"{s.Tax}");
                Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Documents/Edit?handler=SaveConfirm", form)).StatusCode);
            }
            else
            {
                await FetchAsync(admin, "/Inbox?handler=Confirm", Row(id, title, ("seen", seen), ("documentDate", "2026-11-05"), ("TagIds", s.Tax)));
            }

            var document = await StateAsync(id);
            var notes = RecognitionNotes.Of(document);
            Assert.Equal((ReviewState.Reviewed, "Rechnung 4711", s.Household, s.Phone), (document.ReviewState, document.Title, document.RecipientId, document.CorrespondentId));
            Assert.Equal((new DateTime(2026, 11, 5), RecognitionSource.User), (document.DocumentDate!.Value.Date, notes[RecognitionField.Date]!.Source));
            Assert.Equal([s.Insurance, s.Tax], document.DocumentTags.Select(t => t.TagId).Order());

            // nobody has seen these: they are not confirmed, and so teach nothing
            Assert.All([RecognitionField.Title, RecognitionField.Recipient, RecognitionField.Correspondent, RecognitionField.Tag(s.Insurance)], f => Assert.False(notes[f]!.Confirmed, f));
        }
    }

    [DbFact]
    public async Task The_status_tells_a_changed_document_by_its_version()
    {
        var s = await SeedAsync();
        var id = await DocAsync(s.Admin, "Wartet auf MatAi");
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        async Task<JsonElement> StatusAsync() => JsonDocument.Parse(await PageAsync(admin, $"/Inbox?handler=Status&ids={id}")).RootElement[0];

        var before = await StatusAsync();
        Assert.Contains($"data-version=\"{before.GetProperty("version").GetString()}\"", Card(await PageAsync(admin, "/Inbox"), id));
        Assert.False(before.GetProperty("busy").GetBoolean());

        await ChangeAsync(id, d => (d.CorrespondentId, d.UpdateDate) = (s.Phone, d.UpdateDate.AddSeconds(1)));
        Assert.NotEqual(before.GetProperty("version").GetString(), (await StatusAsync()).GetProperty("version").GetString());
    }

    [DbFact]
    public async Task Another_recipient_takes_the_presets_of_the_one_before_with_it()
    {
        var s = await SeedAsync();
        async Task<long> LetterAsync(string title) => await DocAsync(s.Admin, title, d =>
        {
            d.RecipientId = s.Household;
            d.ProjectId = s.House;
            d.DocumentTags.Add(Stamp(new DocumentTag { TagId = s.Insurance }));
            d.DocumentTags.Add(Stamp(new DocumentTag { TagId = s.Tax }));
            Notes(d,
                (RecognitionField.Recipient, new() { Source = RecognitionSource.Marks, Kind = ReasonKind.Name, Unsure = true }),
                (RecognitionField.Project, new() { Source = RecognitionSource.Preset, RecipientId = s.Household }),
                (RecognitionField.Tag(s.Insurance), new() { Source = RecognitionSource.Preset, RecipientId = s.Household }),
                (RecognitionField.Tag(s.Tax), RecognitionNote.ByUser));
        });
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);

        // in a row the page has swapped them already and sends what the person saw
        var row = await LetterAsync("Doch die Firma");
        await FetchAsync(admin, "/Inbox?handler=Confirm", Row(row, "Doch die Firma", ("RecipientId", s.Company), ("TagIds", $"{s.Tax},{s.Invoices}")));

        // the values for a selection know nothing of the presets: the server swaps them
        var selected = await LetterAsync("Doch die Firma, mit der Auswahl");
        await FetchAsync(admin, "/Inbox?handler=Bulk", new() { ["selectedIds"] = $"{selected}", ["action"] = "confirm", ["BulkRecipientId"] = $"{s.Company}" });

        foreach (var id in new[] { row, selected })
        {
            var document = await StateAsync(id);
            var notes = RecognitionNotes.Of(document);
            Assert.Equal((ReviewState.Reviewed, s.Company, null), (document.ReviewState, document.RecipientId, document.ProjectId));
            Assert.Equal([s.Invoices, s.Tax], document.DocumentTags.Select(t => t.TagId).Order());
            Assert.Equal(RecognitionSource.User, notes[RecognitionField.Recipient]!.Source);
            Assert.Equal((RecognitionSource.Preset, s.Company, true),
                (notes[RecognitionField.Tag(s.Invoices)]!.Source, notes[RecognitionField.Tag(s.Invoices)]!.RecipientId, notes[RecognitionField.Tag(s.Invoices)]!.Confirmed));
            Assert.False(notes.IsTagRefused(s.Insurance, isOnDocument: false));
        }
    }

    [DbFact]
    public async Task A_selection_takes_what_was_typed_into_its_rows_with_it()
    {
        var s = await SeedAsync();
        var changed = await DocAsync(s.Admin, "Scan 0001");
        var unread = await DocAsync(s.Admin, "Fund ungelesen", d => d.OcrState = OcrState.Deferred);
        var busy = await DocAsync(s.Admin, "Wird noch gelesen", d => d.OcrState = OcrState.Pending);

        var form = Row(changed, "Mietvertrag", ("CorrespondentId", s.Phone), ("TagIds", s.Tax)).ToDictionary(f => $"edits[0].{f.Key}", f => f.Value);
        form["selectedIds"] = $"{changed},{unread},{busy}";
        form["BulkTagIds"] = $"{s.Invoices}";
        form["action"] = "confirm";
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var answer = await FetchAsync(admin, "/Inbox?handler=Bulk", form);
        Assert.Equal("2 abgelegt, 1 noch in Verarbeitung", answer.GetProperty("text").GetString());

        var taken = await StateAsync(changed);
        Assert.Equal((ReviewState.Reviewed, "Mietvertrag", s.Phone), (taken.ReviewState, taken.Title, taken.CorrespondentId));
        Assert.Equal([s.Invoices, s.Tax], taken.DocumentTags.Select(t => t.TagId).Order());

        // a found file nobody has read is read now
        Assert.Equal((ReviewState.Reviewed, OcrState.Pending), ((await StateAsync(unread)).ReviewState, (await StateAsync(unread)).OcrState));
        Assert.Equal(ReviewState.Pending, (await StateAsync(busy)).ReviewState);
    }

    [DbFact]
    public async Task Selecting_everything_says_what_still_waits()
    {
        var s = await SeedAsync();
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AddRange(Enumerable.Range(1, 53).Select(i => NewDocument(s, s.Alice, $"Stapel {i:00}")));
            await db.SaveChangesAsync();
        }

        var alice = await SignInAsync("alice", Password);
        var page = await PageAsync(alice, "/Inbox?Search=Stapel");
        Assert.Contains("data-total=\"53\" data-most=\"50\"", Regex.Replace(page, @"\s+", " "));

        var ids = Regex.Matches(page, "data-doc-id=\"(\\d+)\"").Select(m => m.Groups[1].Value);
        var answer = await FetchAsync(alice, "/Inbox?handler=Bulk&Search=Stapel", new() { ["selectedIds"] = string.Join(',', ids), ["allMatching"] = "true", ["action"] = "confirm" });
        Assert.Equal("50 abgelegt, 3 noch im Eingang", answer.GetProperty("text").GetString());
        Assert.Equal((50, 3), (answer.GetProperty("gone").GetArrayLength(), answer.GetProperty("total").GetInt32()));
    }

    [DbFact]
    public async Task Without_the_script_the_page_comes_back_with_the_message()
    {
        var s = await SeedAsync();
        var id = await DocAsync(s.Admin, "Ohne Skript");
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var form = Row(id, "Ohne Skript");
        form["__RequestVerificationToken"] = Browser.Antiforgery(await PageAsync(admin, "/Inbox"));

        var response = await admin.PostAsync("/Inbox?handler=Confirm&Sort=title", form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var back = Browser.PathOf(response.Headers.Location!);
        Assert.Contains("Sort=title", back);
        Assert.Contains("„Ohne Skript“ in das Archiv übernommen", await PageAsync(admin, back));

        // somebody clicks the button of an old page once more: nothing is filed or written again
        var again = await FetchAsync(admin, "/Inbox?handler=Confirm", Row(id, "Anderer Titel"));
        Assert.Equal(("info", "Ohne Skript"), (again.GetProperty("tone").GetString(), (await StateAsync(id)).Title));
        Assert.Equal([id], again.GetProperty("gone").EnumerateArray().Select(e => e.GetInt64()));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/Inbox?handler=Row&id={id}")).StatusCode);
    }

    [DbFact]
    public async Task A_tag_the_chosen_recipient_brings_along_can_be_taken_off_at_once()
    {
        var s = await SeedAsync();
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);

        // the page put the tag in with the recipient, the person took it off again
        var single = await DocAsync(s.Admin, "Ohne Schlagwort");
        await FetchAsync(admin, "/Inbox?handler=Confirm", Row(single, "Ohne Schlagwort", ("RecipientId", s.Household)));

        // changed in its row to one recipient, and the selection sets another
        var selected = await DocAsync(s.Admin, "Mit der Auswahl");
        var form = Row(selected, "Mit der Auswahl", ("RecipientId", s.Household), ("TagIds", s.Insurance)).ToDictionary(p => $"edits[0].{p.Key}", p => p.Value);
        (form["selectedIds"], form["action"], form["BulkRecipientId"]) = ($"{selected}", "confirm", $"{s.Company}");
        await FetchAsync(admin, "/Inbox?handler=Bulk", form);

        var (one, other) = (await StateAsync(single), await StateAsync(selected));
        Assert.Equal((ReviewState.Reviewed, s.Household, 0), (one.ReviewState, one.RecipientId, one.DocumentTags.Count));
        Assert.Equal((ReviewState.Reviewed, s.Company), (other.ReviewState, other.RecipientId));
        Assert.Equal([s.Invoices], other.DocumentTags.Select(t => t.TagId));
    }

    [DbFact]
    public async Task The_document_page_keeps_suggestions_until_the_document_is_taken_over()
    {
        var s = await SeedAsync();
        var id = await StagedAsync(s.Admin, "Versicherungsschein", d =>
        {
            d.RecipientId = s.Household;
            d.CorrespondentId = s.Phone;
            d.GrossAmount = 119m;
            d.Currency = "EUR";
            Notes(d,
                (RecognitionField.Recipient, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Address }),
                (RecognitionField.Correspondent, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Position, Value = "Telefon Nord" }),
                (RecognitionField.Amount, new() { Source = RecognitionSource.Text, Kind = ReasonKind.Label, Value = "Gesamtbetrag 119,00" }));
        });
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var page = await PageAsync(admin, $"/Documents/Edit?id={id}&returnUrl=%2FInbox%3FSort%3Dtitle");
        Assert.Contains("Name und Anschrift im Adressfeld", Reason(page, "Input.RecipientId"));
        Assert.Contains("Oben im Schreiben: Telefon Nord", Reason(page, "Input.CorrespondentId"));
        Assert.Contains("Im Text: Gesamtbetrag 119,00", Reason(page, "Input.GrossAmount"));

        // a plain save: the emptied correspondent is the decision of the person, everything else is a suggestion as before
        var form = Edit(id, "Versicherungsschein", s.Location, page);
        form["Input.HasRecipient"] = "true";
        form["Input.RecipientId"] = $"{s.Household}";
        form["Input.CorrespondentId"] = "";
        form["Input.GrossAmount"] = "119,00";
        form["Input.Currency"] = "EUR";
        var saved = await admin.PostAsync("/Documents/Edit", form);
        Assert.Equal("/Inbox?Sort=title", Browser.PathOf(saved.Headers.Location!));
        Assert.Contains("Gespeichert.", await PageAsync(admin, "/Inbox?Sort=title"));

        var document = await StateAsync(id);
        var notes = RecognitionNotes.Of(document);
        Assert.Equal((null, RecognitionSource.User), (document.CorrespondentId, notes[RecognitionField.Correspondent]!.Source));
        Assert.False(notes[RecognitionField.Recipient]!.Confirmed);
        Assert.False(notes[RecognitionField.Amount]!.Confirmed);
        Assert.Null(notes[RecognitionField.Location]); // the page shows the default location: nobody chose it

        // taken over with another recipient: the file goes where the new one belongs, the rest is confirmed
        form["Input.RecipientId"] = $"{s.Company}";
        form["SelectedTagIds"] = $"{s.Invoices}";
        var taken = await admin.PostAsync("/Documents/Edit?handler=SaveConfirm", form);
        Assert.Equal(HttpStatusCode.Redirect, taken.StatusCode);
        document = await StateAsync(id);
        notes = RecognitionNotes.Of(document);
        Assert.Equal((ReviewState.Reviewed, s.Company), (document.ReviewState, document.RecipientId));
        Assert.StartsWith("Firma A GmbH/", document.RelativePath);
        Assert.True(File.Exists(Path.Combine(site.DataFolder, "archiv", document.RelativePath)));
        Assert.True(notes[RecognitionField.Amount]!.Confirmed);

        // in the archive a save moves the file with the recipient, and without the field the document keeps it
        form.Remove("Input.HasRecipient");
        form.Remove("Input.RecipientId");
        form["Input.Title"] = "Police 2026";
        await admin.PostAsync("/Documents/Edit", form);
        document = await StateAsync(id);
        Assert.Equal((s.Company, "Firma A GmbH/Police 2026.pdf"), (document.RecipientId, document.RelativePath));
    }

    [DbFact]
    public async Task Saving_a_document_of_the_archive_confirms_it()
    {
        var s = await SeedAsync();
        var id = await DocAsync(s.Admin, "Automatisch abgelegt", d =>
        {
            d.ReviewState = ReviewState.Reviewed;
            d.IsAutoFiled = true;
            d.RecipientId = s.Company;
            Notes(d, (RecognitionField.Recipient, new() { Source = RecognitionSource.Learned, Kind = ReasonKind.Similar, Count = 2 }));
        });
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var form = Edit(id, "Automatisch abgelegt", s.Location, await PageAsync(admin, $"/Documents/Edit?id={id}"));
        form["Input.HasRecipient"] = "true";
        form["Input.RecipientId"] = $"{s.Company}";
        await admin.PostAsync("/Documents/Edit", form);

        var document = await StateAsync(id);
        Assert.False(document.IsAutoFiled);
        Assert.True(RecognitionNotes.Of(document)[RecognitionField.Recipient]!.Confirmed);
        Assert.DoesNotContain("data-reason-for=\"Input.RecipientId\"", await PageAsync(admin, $"/Documents/Edit?id={id}"));
    }

    [DbFact]
    public async Task Reading_again_and_analyzing_again_lead_back_to_where_the_person_came_from()
    {
        var s = await SeedAsync();
        var id = await DocAsync(s.Admin, "Schlecht gelesen");
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var page = await PageAsync(admin, $"/Documents/Edit?id={id}&returnUrl=%2FInbox");
        Assert.Matches("(?s)name=\"overwrite\"[^>]*data-confirm=|data-confirm=[^>]*name=\"overwrite\"", page);

        var form = new Dictionary<string, string> { ["Id"] = $"{id}", ["ReturnUrl"] = "/Inbox", ["__RequestVerificationToken"] = Browser.Antiforgery(page) };
        foreach (var handler in new[] { "Reanalyze", "ReadAgain" })
        {
            var response = await admin.PostAsync($"/Documents/Edit?handler={handler}", form);
            Assert.Contains("returnUrl=%2FInbox", Browser.PathOf(response.Headers.Location!));
        }

        Assert.Equal(OcrState.Pending, (await StateAsync(id)).OcrState);

        // while it is read there is nothing to analyze
        Assert.DoesNotContain("handler=Reanalyze", await PageAsync(admin, $"/Documents/Edit?id={id}"));
    }

    [DbFact]
    public async Task The_list_filters_by_recipient()
    {
        var s = await SeedAsync();
        await DocAsync(s.Admin, "Liste Haushalt", d => { d.ReviewState = ReviewState.Reviewed; d.RecipientId = s.Household; });
        await DocAsync(s.Admin, "Liste Firma", d => { d.ReviewState = ReviewState.Reviewed; d.RecipientId = s.Company; });
        await DocAsync(s.Admin, "Liste niemand", d => d.ReviewState = ReviewState.Reviewed);
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);

        var company = await PageAsync(admin, $"/Documents?Search=Liste&RecipientIds={s.Company}&View=gallery");
        Assert.Contains("Für Firma A GmbH", company);
        Assert.Contains("Empfänger: Firma A GmbH", company);
        Assert.DoesNotContain("Liste Haushalt", company);
        Assert.DoesNotContain("Liste niemand", company);

        var nobody = await PageAsync(admin, "/Documents?Search=Liste&RecipientIds=0&View=list");
        Assert.Contains("Liste niemand", nobody);
        Assert.DoesNotContain("Liste Firma", nobody);
    }

    [DbFact]
    public async Task An_upload_takes_the_chosen_recipient_and_the_own_name_is_no_correspondent()
    {
        var s = await SeedAsync();
        var admin = await SignInAsync(PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var page = await PageAsync(admin, "/Documents/Upload");
        Assert.Contains("name=\"RecipientId\"", page);

        using var content = new MultipartFormDataContent
        {
            { new StringContent(Browser.Antiforgery(page)), "__RequestVerificationToken" },
            { new StringContent($"{s.Company}"), "recipientId" },
            { new ByteArrayContent("%PDF-1.4 Rechnung für Firma A"u8.ToArray()), "file", "Rechnung Firma A.pdf" },
        };
        var response = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/Documents/Upload?handler=Ajax") { Content = content });
        var id = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetInt64();
        Assert.Equal(s.Company, (await StateAsync(id)).RecipientId);

        var letter = await DocAsync(s.Admin, "Brief", d => d.OcrText = "Malerbetrieb Klecks GmbH\nHafenstraße 3\n20457 Hamburg\n\nFirma A GmbH\nMusterstraße 1\n20457 Hamburg\n\nFamilie Mustermann\n\nRechnung");
        var names = JsonDocument.Parse(await PageAsync(admin, $"/QuickCreate?handler=Suggest&documentId={letter}")).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("name").GetString()).ToList();
        Assert.Contains("Malerbetrieb Klecks GmbH", names);
        Assert.DoesNotContain(names, n => n!.Contains("Firma A") || n.Contains("Mustermann"));
    }

    // ---- helpers

    private static T Stamp<T>(T entity)
        where T : class
    {
        var now = DateTime.UtcNow;
        dynamic e = entity;
        e.CreateDate = now;
        e.UpdateDate = now;
        if (entity is not DocumentTag) { e.UpdateState = UpdateState.Created; }
        return entity;
    }

    private static void Notes(Document document, params (string Field, RecognitionNote Note)[] entries)
    {
        var notes = new RecognitionNotes();
        foreach (var (field, note) in entries) { notes.Set(field, note); }
        notes.SaveTo(document);
    }

    /// <summary>A file a storage search found, read, waiting in the inbox: taking it over moves nothing.</summary>
    private static Document NewDocument(Seed s, long owner, string title) => Stamp(new Document
    {
        Token = Guid.NewGuid(), Title = title, OriginalFileName = title + ".pdf", RelativePath = $"fund/{Guid.NewGuid():N}.pdf", StorageLocationId = s.Location, OwnerId = owner,
        Origin = DocumentOrigin.StorageScan, ReviewState = ReviewState.Pending, OcrState = OcrState.Done, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
    });

    private async Task<long> DocAsync(long owner, string title, Action<Document>? with = null)
    {
        var document = NewDocument(await SeedAsync(), owner, title);
        with?.Invoke(document);
        return await AddAsync(document);
    }

    /// <summary>An uploaded document with its file in the staging area.</summary>
    private async Task<long> StagedAsync(long owner, string title, Action<Document> with)
    {
        var document = NewDocument(await SeedAsync(), owner, title);
        (document.Origin, document.IsStaged, document.StorageLocationId, document.RelativePath) = (DocumentOrigin.Upload, true, null, $"{Guid.NewGuid():N}.pdf");
        with(document);
        using (var scope = site.Services.CreateScope())
        {
            var path = scope.ServiceProvider.GetRequiredService<DocumentStorageService>().GetStagedAbsolutePath(document.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "%PDF-1.4 " + title);
        }

        return await AddAsync(document);
    }

    private async Task<long> AddAsync(Document document)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task ChangeAsync(long id, Action<Document> change)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        change(await db.Documents.Include(d => d.DocumentTags).SingleAsync(d => d.Id == id));
        await db.SaveChangesAsync();
    }

    /// <summary>What the form says it showed (the page is decoded already, so the value ends with the brace of the JSON).</summary>
    private static string Seen(string html) => Regex.Match(html, "(?i)name=\"seen\"[^{]*(?<json>\\{.*?\\})\"").Groups["json"].Value;

    private async Task<Document> StateAsync(long id)
    {
        using var scope = site.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.AsNoTracking().Include(d => d.DocumentTags).SingleAsync(d => d.Id == id);
    }

    /// <summary>A signed-in browser with German pages.</summary>
    private async Task<Browser> SignInAsync(string user, string password)
    {
        var browser = new Browser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.SignInAsync("/Account/Login?local=1", user, password)).StatusCode);
        browser.Set(".AspNetCore.Culture", "c=de-DE|uic=de-DE");
        return browser;
    }

    private static async Task<string> PageAsync(Browser browser, string path)
    {
        var response = await browser.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    /// <summary>An action as the page script sends it: the answer is for the script.</summary>
    private static async Task<JsonElement> FetchAsync(Browser browser, string path, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = Browser.Antiforgery(await (await browser.GetAsync("/Documents/Upload")).Content.ReadAsStringAsync());
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Requested-With", "fetch");
        var response = await browser.SendAsync(request);
        Assert.Equal((HttpStatusCode.OK, "application/json"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    /// <summary>The form of a row: every field, empty unless given.</summary>
    private static Dictionary<string, string> Row(long id, string title, params (string Name, object Value)[] values)
    {
        var form = new Dictionary<string, string>
        {
            ["id"] = $"{id}", ["hasRecipient"] = "true", ["title"] = title, ["RecipientId"] = "", ["CorrespondentId"] = "", ["DocumentTypeId"] = "", ["documentDate"] = "",
            ["ProjectId"] = "", ["TagIds"] = "", ["mode"] = "keep",
        };
        foreach (var (name, value) in values) { form[name] = $"{value}"; }
        return form;
    }

    private static Dictionary<string, string> Edit(long id, string title, long location, string page) => new()
    {
        ["Id"] = $"{id}", ["ReturnUrl"] = "/Inbox?Sort=title", ["Input.Title"] = title, ["Input.StorageLocationId"] = $"{location}",
        ["__RequestVerificationToken"] = Browser.Antiforgery(page),
    };

    /// <summary>The card of one document in the inbox page.</summary>
    private static string Card(string html, long id)
    {
        var start = html.IndexOf($"data-doc-id=\"{id}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"document {id} is not in the inbox");
        return html[start..html.IndexOf("</article>", start, StringComparison.Ordinal)];
    }

    /// <summary>The words of the reasons beside one field, without markup.</summary>
    private static string Reason(string html, string input)
    {
        var lines = Regex.Matches(html, $"(?s)<span class=\"mp-why__line\" data-reason-for=\"{Regex.Escape(input)}\".*?</span>").Select(m => Regex.Replace(m.Value, "<[^>]+>", " "));
        return Regex.Replace(string.Join(" ", lines), @"\s+", " ");
    }
}

/// <summary>An archive without recipients looks as it did before there were any, but for one line in the inbox of an administrator.</summary>
public sealed class NoRecipientsTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    [DbFact]
    public async Task Without_recipients_only_the_administrator_reads_about_them()
    {
        const string password = "Alice-Passw0rd!";
        const string hint = "<a href=\"/Recipients\">Empfänger anlegen, damit Dokumente zugeordnet werden</a>";
        long id;
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var alice = await scope.ServiceProvider.GetRequiredService<SignInService>().CreateUserAsync("alice", "Alice", null, password, "User", isActive: true, actingUserId: null);
            var now = DateTime.UtcNow;
            var document = new Document
            {
                Token = Guid.NewGuid(), Title = "Brief", OriginalFileName = "Brief.pdf", OwnerId = alice.Id, IsCommon = true, IsStaged = true, ReviewState = ReviewState.Pending,
                OcrState = OcrState.Done, ContentHash = Guid.NewGuid().ToString("N"), CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created,
            };
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            id = document.Id;
        }

        foreach (var (user, secret, isAdmin) in new[] { (PaperFactory.AdminUser, PaperFactory.AdminPassword, true), ("alice", password, false) })
        {
            var browser = new Browser(site);
            await browser.SignInAsync("/Account/Login?local=1", user, secret);
            browser.Set(".AspNetCore.Culture", "c=de-DE|uic=de-DE");
            foreach (var path in new[] { "/Inbox", $"/Documents/Edit?id={id}", "/Documents/Upload", "/Documents?View=list" })
            {
                var page = WebUtility.HtmlDecode(await (await browser.GetAsync(path)).Content.ReadAsStringAsync());
                Assert.Contains(path == "/Documents/Upload" ? "CorrespondentId" : "Brief", page);
                Assert.Equal(isAdmin && path == "/Inbox", page.Contains(hint));
                Assert.DoesNotContain("RecipientId", page);
            }
        }
    }
}
