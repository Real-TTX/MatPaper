using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using s2industries.ZUGFeRD;

namespace MatPaper.Tests;

/// <summary>
/// The analysis of a document with recipients in the database: for whom it is and what that brings along, e-invoices in both directions, what a person decided
/// while the file was being read, the archive, and the background service that does it one document after the other. All names and numbers are invented.
/// </summary>
public sealed class RecipientAnalysisTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string CompanyVat = "DE811907980", OtherVat = "DE136695976", SupplierVat = "DE129273398";

    private sealed record Seeded(
        long Company, long Other, long Home, long CompanyTag, long OtherTag, long HomeTag, long CompanyProject, long Archive, long CompanyArchive,
        long Supplier, long Invoice, long Credit, string ArchiveRoot, string CompanyRoot);

    private static Seeded? _seeded;
    private static string? _seededFor;

    // ----- the recipient and its presets ------------------------------------------------------------------

    [DbFact]
    public async Task A_letter_to_the_company_gets_its_recipient_tags_project_and_place_and_another_recipient_swaps_them()
    {
        var seed = await SeedAsync();
        var id = await AddAsync(d =>
        {
            d.IsStaged = true;
            d.OcrText = Letter("Elektro Muster GmbH\nHerrn Max Mustermann\nIndustriestr. 7\n50829 Köln");
        });

        var first = await AnalyzeAsync(id);
        Assert.Equal((seed.Company, seed.CompanyProject, seed.CompanyArchive), (first.RecipientId!.Value, first.ProjectId!.Value, first.StorageLocationId!.Value));
        Assert.Equal([seed.CompanyTag], first.DocumentTags.Select(t => t.TagId));
        Assert.Equal(seed.Supplier, first.CorrespondentId); // its name in the letterhead is enough, nobody has to open the inbox for that

        var notes = RecognitionNotes.Of(first);
        Assert.Equal((RecognitionSource.Marks, ReasonKind.Address), (notes[RecognitionField.Recipient]!.Source, notes[RecognitionField.Recipient]!.Kind));
        Assert.Equal((RecognitionSource.Text, ReasonKind.Name), (notes[RecognitionField.Correspondent]!.Source, notes[RecognitionField.Correspondent]!.Kind));
        foreach (var field in new[] { RecognitionField.Tag(seed.CompanyTag), RecognitionField.Project, RecognitionField.Location })
        {
            Assert.Equal((RecognitionSource.Preset, seed.Company), (notes[field]!.Source, notes[field]!.RecipientId!.Value));
        }

        // the text is read better: it was to the household all along
        await UpdateAsync(id, d => d.OcrText = Letter("Familie Mustermann\nLindenweg 12\n50667 Köln"));
        Assert.True(await RecogniseAsync(id));
        var second = await LoadAsync(id);
        Assert.Equal((seed.Home, (long?)null, (long?)null), (second.RecipientId!.Value, second.ProjectId, second.StorageLocationId));
        Assert.Equal([seed.HomeTag], second.DocumentTags.Select(t => t.TagId));

        // and once more finds the same: nothing to save
        Assert.False(await RecogniseAsync(id));
    }

    [DbFact]
    public async Task A_guessed_recipient_puts_the_document_into_no_project_others_see()
    {
        var seed = await SeedAsync();
        var id = await AddAsync(d => d.OcrText = Letter("Frau Sabine Beispiel\nc/o Elektro Muster GmbH\nIndustriestr. 7\n50829 Köln"));
        var document = await AnalyzeAsync(id);
        Assert.True(RecognitionNotes.Of(document)[RecognitionField.Recipient] is { Unsure: true }, document.Recognition);
        Assert.Equal((seed.Company, (long?)null), (document.RecipientId!.Value, document.ProjectId));
        Assert.Equal([seed.CompanyTag], document.DocumentTags.Select(t => t.TagId));
    }

    [DbFact]
    public async Task A_recipient_of_MatAi_hands_on_its_presets_when_a_person_takes_it_over()
    {
        var seed = await SeedAsync();
        var id = await AddAsync(d =>
        {
            (d.RecipientId, d.OcrText, d.Title, d.ReviewState, d.RelativePath) = (seed.Company, "Notiz ohne Namen", "Von MatAi", ReviewState.Pending, "Von MatAi.pdf");
            d.StorageLocationId = seed.Archive;
            Note(d, RecognitionField.Recipient, new RecognitionNote { Source = RecognitionSource.Ai, Kind = ReasonKind.Ai, Unsure = true });
        });

        // the recognition comes by again: it is still a guess
        await RecogniseAsync(id);
        var waiting = await LoadAsync(id);
        Assert.Equal((seed.Company, (long?)null, 0), (waiting.RecipientId!.Value, waiting.ProjectId, waiting.DocumentTags.Count));

        await ConfirmAsync(id);
        var taken = await LoadAsync(id);
        Assert.Equal((ReviewState.Reviewed, seed.CompanyProject), (taken.ReviewState, taken.ProjectId!.Value));
        Assert.Equal([seed.CompanyTag], taken.DocumentTags.Select(t => t.TagId));
    }

    [DbFact]
    public async Task What_is_taken_over_is_the_document_as_the_person_had_it()
    {
        var seed = await SeedAsync();
        var name = Guid.NewGuid().ToString("N") + ".pdf";
        await File.WriteAllTextAsync(Path.Combine(StagingRoot, name), "%PDF-1.4 taken over");
        var id = await AddAsync(d =>
        {
            (d.IsStaged, d.RelativePath, d.Title, d.RecipientId, d.StorageLocationId) = (true, name, "Während der Ablage", seed.Company, seed.CompanyArchive);
            Note(d, RecognitionField.Recipient, new RecognitionNote { Source = RecognitionSource.Marks, Kind = ReasonKind.Address });
            Note(d, RecognitionField.Location, new RecognitionNote { Source = RecognitionSource.Preset, RecipientId = seed.Company });
        });

        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var held = await db.Documents.Include(d => d.DocumentTags).SingleAsync(d => d.Id == id);

            // the recognition gets to it while the files of the selection before it are moved
            await UpdateAsync(id, d =>
            {
                (d.RecipientId, d.StorageLocationId, d.CorrespondentId) = (seed.Other, null, seed.Supplier);
                d.DocumentTags.Add(new DocumentTag { TagId = seed.OtherTag, CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow });
            });

            var result = await scope.ServiceProvider.GetRequiredService<DocumentActions>().ConfirmAsync(held, held.StorageLocationId, refile: false, default);
            Assert.True(result.Success, result.Error);
        }

        var document = await LoadAsync(id);
        Assert.Equal((seed.Company, seed.CompanyArchive, (long?)null), (document.RecipientId!.Value, document.StorageLocationId!.Value, document.CorrespondentId));
        Assert.Empty(document.DocumentTags);
        Assert.True(File.Exists(Path.Combine(seed.CompanyRoot, document.RelativePath)));
    }

    [DbFact]
    public async Task A_document_taken_over_while_it_waited_for_the_recognition_is_left_alone()
    {
        var seed = await SeedAsync();
        var id = await AddAsync(d => (d.ReviewState, d.OcrText) = (ReviewState.Reviewed, Letter("Elektro Muster GmbH\nIndustriestr. 7\n50829 Köln")));
        using (var scope = site.Services.CreateScope())
        {
            Assert.False(await scope.ServiceProvider.GetRequiredService<DocumentRecognitionService>().RecogniseAsync(id, default, ArchiveWork.None));
        }

        Assert.Null((await LoadAsync(id)).RecipientId);
        Assert.True(await RecogniseAsync(id)); // somebody asked for the archive
        Assert.Equal(seed.Company, (await LoadAsync(id)).RecipientId);
    }

    [DbFact]
    public async Task The_amounts_of_the_archive_are_read_again_when_somebody_asks()
    {
        await SeedAsync();
        const string invoice = "Rechnung\nNettobetrag 100,00 €\nMwSt. 19 % 19,00 €\nRechnungsbetrag 119,00 €";
        Task<long> Archived(string text, decimal? gross, Action<Document>? more = null) => AddAsync(d =>
        {
            (d.ReviewState, d.OcrText, d.GrossAmount) = (ReviewState.Reviewed, text, gross);
            more?.Invoke(d);
        });
        var empty = await Archived(invoice, null);
        var net = await Archived(invoice, 100m);
        var tax = await Archived(invoice, 19m);
        var bare = await Archived(invoice, 119m);
        var typed = await Archived(invoice, 50m);
        var emptied = await Archived(invoice, null, d => d.Recognition = """{"amount":{"s":"user","c":true}}""");
        var doubtful = await Archived("Rechnung\nStuhl 40,00\nTisch 90,00\nSumme 40,00", null);

        using (var scope = site.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DocumentRecognitionService>();
            foreach (var id in new[] { empty, net, tax, bare, typed, emptied, doubtful })
            {
                await service.RecogniseAsync(id, default, ArchiveWork.Amounts);
            }
        }

        foreach (var id in new[] { empty, net, tax, bare })
        {
            var read = await LoadAsync(id);
            Assert.Equal((119m, 100m, 19m), (read.GrossAmount, read.NetAmount, read.TaxAmount));
            Assert.Null(read.RecipientId); // nothing else was asked for
        }

        Assert.Equal(50m, (await LoadAsync(typed)).GrossAmount); // may be what a person entered
        Assert.Null((await LoadAsync(emptied)).GrossAmount);
        Assert.Null((await LoadAsync(doubtful)).GrossAmount);
    }

    [DbFact]
    public async Task The_documents_of_a_deleted_recipient_count_as_without_one()
    {
        await SeedAsync();
        var gone = await AddRecipientAsync("Doppelt angelegt", UpdateState.Deleted);
        var id = await AddAsync(d => (d.ReviewState, d.OcrText, d.RecipientId) = (ReviewState.Reviewed, "Text", gone));
        using var scope = site.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<RecognitionJobs>().WithoutRecipient().AnyAsync(d => d.Id == id));
    }

    [DbFact]
    public async Task A_doubtful_total_says_so_and_a_credit_note_filed_as_an_invoice_keeps_its_minus()
    {
        var seed = await SeedAsync();
        var guess = await AnalyzeAsync(await AddAsync(d => d.OcrText = "Rechnung\nStuhl 40,00\nTisch 90,00\nSumme 40,00"));
        Assert.True(RecognitionNotes.Of(guess)[RecognitionField.Amount] is { Unsure: true, Value.Length: > 0 });

        await SetTypeAsync(seed.Credit, UpdateState.Deleted);
        var credit = await AnalyzeAsync(await AddAsync(d => d.OcrText = "Gutschrift Nr. 88\nDatum 05.06.2026\nWir erstatten Ihnen:\nGesamtbetrag 119,00 EUR"));
        await SetTypeAsync(seed.Credit, UpdateState.Created);
        Assert.Equal(-119m, credit.GrossAmount);
    }

    [DbFact]
    public async Task What_a_person_or_the_import_gave_stays_and_a_tag_taken_off_does_not_come_back()
    {
        var seed = await SeedAsync();
        var id = await AddAsync(d =>
        {
            d.OcrText = Letter("Elektro Muster GmbH\nIndustriestr. 7\n50829 Köln");
            d.RecipientId = seed.Home;
            Note(d, RecognitionField.Recipient, new RecognitionNote { Source = RecognitionSource.Import, Kind = ReasonKind.Rule });
            Note(d, RecognitionField.Correspondent, RecognitionNote.ByUser); // emptied on purpose
            Note(d, RecognitionField.Tag(seed.HomeTag), RecognitionNote.ByUser);
        });

        var document = await AnalyzeAsync(id);
        Assert.Equal((seed.Home, (long?)null), (document.RecipientId!.Value, document.CorrespondentId));
        Assert.Empty(document.DocumentTags);

        // asked to overwrite, the same analysis takes what is in the letter
        var overwritten = await AnalyzeAsync(id, new AnalysisOptions { Overwrite = true });
        Assert.Equal((seed.Company, seed.Supplier), (overwritten.RecipientId!.Value, overwritten.CorrespondentId!.Value));
    }

    [DbFact]
    public async Task A_letter_the_company_wrote_is_the_companys_and_goes_to_whom_it_was_written()
    {
        var seed = await SeedAsync();
        var customer = await AddCorrespondentAsync("Bäckerei Morgenrot");
        var id = await AddAsync(d => d.OcrText = $"""
            Elektro Muster GmbH · Industriestr. 7 · 50829 Köln

            Bäckerei Morgenrot
            Am Ofen 3
            50733 Köln

            Angebot 2026-118
            Sehr geehrte Damen und Herren,
            für die Erneuerung Ihrer Verteilung bieten wir Ihnen an:
            Elektro Muster GmbH · Geschäftsführer Max Mustermann · USt-IdNr. {CompanyVat}
            """);

        var document = await AnalyzeAsync(id);
        Assert.Equal((seed.Company, customer), (document.RecipientId!.Value, document.CorrespondentId!.Value));
        Assert.Equal(ReasonKind.Sender, RecognitionNotes.Of(document)[RecognitionField.Recipient]!.Kind);
    }

    // ----- e-invoices -------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_e_invoice_says_for_whom_it_is_and_its_seller_is_the_correspondent_there_already_is()
    {
        var seed = await SeedAsync();
        var id = await AddInvoiceAsync(Invoice("RE-4711", InvoiceType.Invoice, ("Großhandel Nordlicht GmbH", SupplierVat), ("Einkauf", CompanyVat), 1190m));

        var document = await AnalyzeAsync(id);
        Assert.Equal((seed.Company, seed.Supplier, seed.Invoice), (document.RecipientId!.Value, document.CorrespondentId!.Value, document.DocumentTypeId!.Value));
        Assert.Equal(("RE-4711", new DateTime(2026, 6, 5), 1190m, 1000m, true), (document.InvoiceNumber, document.DocumentDate!.Value.Date, document.GrossAmount, document.NetAmount, document.IsEInvoice));
        Assert.Equal(SupplierVat, document.SellerVatId);

        var notes = RecognitionNotes.Of(document);
        Assert.Equal((RecognitionSource.EInvoice, ReasonKind.Buyer), (notes[RecognitionField.Recipient]!.Source, notes[RecognitionField.Recipient]!.Kind));
        Assert.Equal((RecognitionSource.EInvoice, ReasonKind.Seller), (notes[RecognitionField.Correspondent]!.Source, notes[RecognitionField.Correspondent]!.Kind));
        Assert.All([RecognitionField.Type, RecognitionField.Date, RecognitionField.Number, RecognitionField.Amount], f => Assert.Equal(RecognitionSource.EInvoice, notes[f]!.Source));

        // Again without the file: the VAT id of the buyer is not kept with the document, what it said is.
        Assert.False(await RecogniseAsync(id));
        Assert.Equal(seed.Company, (await LoadAsync(id)).RecipientId);
    }

    [DbFact]
    public async Task An_own_invoice_names_the_customer_and_no_correspondent_is_made_of_an_own_company()
    {
        var seed = await SeedAsync();
        var toCustomer = await AnalyzeAsync(await AddInvoiceAsync(Invoice("2026-31", InvoiceType.Invoice, ("Elektro Muster GmbH", CompanyVat), ("Hotel Seeblick KG", null), 238m)));
        Assert.Equal((seed.Company, "Hotel Seeblick KG"), (toCustomer.RecipientId!.Value, toCustomer.Correspondent!.Name));
        Assert.Equal((ReasonKind.Sender, ReasonKind.Buyer),
            (RecognitionNotes.Of(toCustomer)[RecognitionField.Recipient]!.Kind, RecognitionNotes.Of(toCustomer)[RecognitionField.Correspondent]!.Kind));

        // from one own company to the other: for the one that has to pay
        var between = await AnalyzeAsync(await AddInvoiceAsync(Invoice("2026-32", InvoiceType.Invoice, ("Elektro Muster GmbH", CompanyVat), ("Muster Immobilien GbR", OtherVat), 357m)));
        Assert.Equal((seed.Other, (long?)null), (between.RecipientId!.Value, between.CorrespondentId));

        using var scope = site.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Correspondents.AnyAsync(c => c.Name.StartsWith("Elektro Muster")));
    }

    [DbFact]
    public async Task A_credit_note_is_no_invoice()
    {
        var seed = await SeedAsync();
        var invoice = Invoice("GS-12", InvoiceType.CreditNote, ("Großhandel Nordlicht GmbH", SupplierVat), ("Elektro Muster GmbH", CompanyVat), 119m);
        var document = await AnalyzeAsync(await AddInvoiceAsync(invoice));
        Assert.Equal((seed.Credit, -119m, -100m), (document.DocumentTypeId!.Value, document.GrossAmount!.Value, document.NetAmount!.Value));

        await SetTypeAsync(seed.Credit, UpdateState.Deleted);
        try
        {
            Assert.NotEqual(seed.Invoice, (await AnalyzeAsync(await AddInvoiceAsync(invoice))).DocumentTypeId);
        }
        finally
        {
            await SetTypeAsync(seed.Credit, UpdateState.Created);
        }
    }

    [DbFact]
    public async Task An_e_invoice_whose_file_is_gone_is_left_alone()
    {
        var seed = await SeedAsync();
        var id = await AddInvoiceAsync(Invoice("RE-9", InvoiceType.Invoice, ("Großhandel Nordlicht GmbH", SupplierVat), ("Elektro Muster GmbH", CompanyVat), 59.5m));
        var before = await AnalyzeAsync(id);
        File.Delete(Path.Combine(StagingRoot, before.RelativePath));

        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = await db.Documents.SingleAsync(d => d.Id == id);
        document.OcrText = Letter("Familie Mustermann\nLindenweg 12\n50667 Köln");
        var result = await scope.ServiceProvider.GetRequiredService<DocumentAnalysisService>().AnalyzeAsync(document, new AnalysisOptions { Overwrite = true }, null, default);
        Assert.True(result is { FileUnreadable: true, AnythingChanged: false });
        Assert.Equal((seed.Company, 59.5m, before.Recognition), (document.RecipientId!.Value, document.GrossAmount!.Value, document.Recognition));
    }

    [DbFact]
    public async Task An_e_invoice_without_its_data_is_known_by_what_is_kept_of_it_else_by_its_text()
    {
        var seed = await SeedAsync();
        async Task<Document> OfFileWithoutDataAsync(Action<Document> set)
        {
            var name = Guid.NewGuid().ToString("N") + ".pdf";
            await File.WriteAllTextAsync(Path.Combine(StagingRoot, name), "no invoice in here");
            return await AnalyzeAsync(await AddAsync(d =>
            {
                (d.IsEInvoice, d.IsStaged, d.RelativePath, d.OcrText) = (true, true, name, Letter("Familie Mustermann\nLindenweg 12\n50667 Köln"));
                set(d);
            }));
        }

        // the metadata file beside it brought the buyer
        var kept = await OfFileWithoutDataAsync(d => (d.BuyerName, d.GrossAmount) = ("Elektro Muster GmbH", -20m));
        Assert.Equal((seed.Company, seed.Credit, -20m), (kept.RecipientId!.Value, kept.DocumentTypeId!.Value, kept.GrossAmount!.Value));

        // the XML could not be kept at the import: then it is a letter like any other
        var nothing = await OfFileWithoutDataAsync(_ => { });
        Assert.Equal((seed.Home, seed.Supplier), (nothing.RecipientId!.Value, nothing.CorrespondentId!.Value));
    }

    // ----- while the file is being read -------------------------------------------------------------------

    [DbFact]
    public async Task What_a_person_enters_while_the_text_is_being_read_is_kept()
    {
        var seed = await SeedAsync();
        var mine = await AddCorrespondentAsync("Mein Elektriker");
        var id = await AddAsync(d => { d.OcrState = OcrState.Pending; d.OcrText = null; });

        // the reading has begun; now the title, the correspondent and the recipient are saved
        await UpdateAsync(id, d =>
        {
            (d.Title, d.CorrespondentId, d.RecipientId) = ("Neue Verteilung", mine, seed.Home);
            foreach (var field in new[] { RecognitionField.Title, RecognitionField.Correspondent, RecognitionField.Recipient }) { Note(d, field, RecognitionNote.ByUser); }
        });
        await ReadingAsync(id, new TextExtractionResult { Text = "Text\0 mit \ud83d Resten\n" + Letter("Elektro Muster GmbH\nIndustriestr. 7\n50829 Köln"), PageCount = 2, AddressBlock = "Elektro Muster GmbH\nIndustriestr. 7" });

        var document = await LoadAsync(id);
        Assert.Equal(("Neue Verteilung", mine, seed.Home, 2, OcrState.Done), (document.Title, document.CorrespondentId!.Value, document.RecipientId!.Value, document.PageCount, document.OcrState));
        Assert.StartsWith("Text mit  Resten", document.OcrText); // a zero and half a character are nothing PostgreSQL keeps
        Assert.StartsWith("Elektro Muster GmbH", document.AddressBlock);
    }

    [DbFact]
    public async Task A_text_that_could_not_be_read_does_not_replace_the_one_there_is()
    {
        await SeedAsync();
        var had = await AddAsync(d => { d.OcrState = OcrState.Pending; d.OcrText = "Der gute Text"; });
        var never = await AddAsync(d => { d.OcrState = OcrState.Pending; d.OcrText = null; });
        var blank = await AddAsync(d => { d.OcrState = OcrState.Pending; d.OcrText = null; });
        await ReadingAsync(had, new TextExtractionResult { Error = "The text recognition took too long." });
        await ReadingAsync(never, new TextExtractionResult { Error = "The text recognition took too long." });
        await ReadingAsync(blank, new TextExtractionResult { PageCount = 1 });

        Assert.Equal(("Der gute Text", OcrState.Failed), ((await LoadAsync(had)).OcrText, (await LoadAsync(had)).OcrState));
        Assert.Equal(OcrState.Failed, (await LoadAsync(never)).OcrState);
        Assert.Equal(OcrState.Done, (await LoadAsync(blank)).OcrState); // a photo has none, and nothing went wrong
    }

    [DbFact]
    public async Task A_document_filed_past_the_inbox_goes_to_the_place_of_its_recipient_unless_its_rule_names_one()
    {
        var seed = await SeedAsync();
        async Task<Document> FiledAsync(string name, bool ruleNamesPlace)
        {
            await File.WriteAllTextAsync(Path.Combine(seed.ArchiveRoot, name), "scan");
            var id = await AddAsync(d =>
            {
                (d.ReviewState, d.IsAutoFiled, d.OcrState, d.StorageLocationId, d.RelativePath) = (ReviewState.Reviewed, true, OcrState.Pending, seed.Archive, name);
                if (ruleNamesPlace) { Note(d, RecognitionField.Location, new RecognitionNote { Source = RecognitionSource.Import }); }
            });
            await ReadingAsync(id, new TextExtractionResult { Text = Letter("Elektro Muster GmbH\nIndustriestr. 7\n50829 Köln"), PageCount = 1 });
            return await LoadAsync(id);
        }

        var moved = await FiledAsync("a.pdf", ruleNamesPlace: false);
        Assert.Equal((seed.CompanyArchive, true), (moved.StorageLocationId!.Value, moved.IsAutoFiled)); // still nobody has seen it
        Assert.True(File.Exists(Path.Combine(seed.CompanyRoot, moved.RelativePath)));
        Assert.False(File.Exists(Path.Combine(seed.ArchiveRoot, "a.pdf")));

        var kept = await FiledAsync("b.pdf", ruleNamesPlace: true);
        Assert.Equal((seed.Company, seed.Archive), (kept.RecipientId!.Value, kept.StorageLocationId!.Value));
    }

    // ----- the archive ------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_archive_gets_recipients_and_their_tags_only_where_it_is_sure_and_nothing_else_changes()
    {
        var seed = await SeedAsync();
        async Task<Document> RecognisedAsync(string text)
        {
            var id = await AddAsync(d => (d.ReviewState, d.OcrText, d.StorageLocationId, d.RelativePath) = (ReviewState.Reviewed, text, seed.Archive, "x.pdf"));
            await RecogniseAsync(id);
            return await LoadAsync(id);
        }

        var sure = await RecognisedAsync(Letter("Elektro Muster GmbH\nIndustriestr. 7\n50829 Köln"));
        Assert.Equal((seed.Company, (long?)null, seed.Archive, (long?)null, "x.pdf"), (sure.RecipientId!.Value, sure.ProjectId, sure.StorageLocationId!.Value, sure.CorrespondentId, sure.RelativePath));
        Assert.Equal([seed.CompanyTag], sure.DocumentTags.Select(t => t.TagId));

        var onlyNamed = await RecognisedAsync("Protokoll der Begehung\nanwesend waren unter anderem Elektro Muster GmbH und der Architekt\n");
        Assert.Null(onlyNamed.RecipientId);
        Assert.Null(onlyNamed.Recognition);
    }

    // ----- a person confirms, and it is learned from ------------------------------------------------------

    [DbFact]
    public async Task Confirming_makes_the_suggestions_lessons_and_a_document_nobody_saw_teaches_nothing()
    {
        var seed = await SeedAsync();
        const string number = "Vertragskonto 7001234567";
        string Text(int month) => $"Gaswerk Rheinufer\n{number}\nAbschlag für Monat {month}, bitte beachten Sie die Hinweise zum Zählerstand auf der Rückseite.";
        var gas = await AddCorrespondentAsync("Gas Wohnung");
        var id = await AddAsync(d =>
        {
            (d.ReviewState, d.IsAutoFiled, d.OcrText, d.CorrespondentId, d.RecipientId, d.StorageLocationId, d.RelativePath) = (ReviewState.Reviewed, true, Text(1), gas, seed.Home, seed.Archive, "gas.pdf");
            Note(d, RecognitionField.Correspondent, new RecognitionNote { Source = RecognitionSource.Ai });
            Note(d, RecognitionField.Recipient, new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.Name, Unsure = true });
        });
        Assert.Null((await AnalyzeAsync(await AddAsync(d => d.OcrText = Text(2)))).CorrespondentId);

        // put back into the inbox, looked at and confirmed there by a program that knows nothing of recipients
        await UpdateAsync(id, d => d.ReviewState = ReviewState.Pending);
        await ConfirmAsync(id, unseen: RecognitionField.Recipient);
        var confirmed = await LoadAsync(id);
        var notes = RecognitionNotes.Of(confirmed);
        Assert.Equal((ReviewState.Reviewed, false, true, false), (confirmed.ReviewState, confirmed.IsAutoFiled, notes[RecognitionField.Correspondent]!.Confirmed, notes[RecognitionField.Recipient]!.Confirmed));
        var next = await AnalyzeAsync(await AddAsync(d => d.OcrText = Text(3)));
        Assert.Equal((gas, (long?)null), (next.CorrespondentId!.Value, next.RecipientId));

        // once somebody has confirmed the recipient too, the contract number tells it
        await UpdateAsync(id, d => d.ReviewState = ReviewState.Pending);
        await ConfirmAsync(id);
        var later = await AnalyzeAsync(await AddAsync(d => d.OcrText = Text(4)));
        Assert.Equal(seed.Home, later.RecipientId);
        Assert.Equal([seed.HomeTag], later.DocumentTags.Select(t => t.TagId));
        var why = RecognitionNotes.Of(later)[RecognitionField.Recipient]!;
        Assert.Equal((RecognitionSource.Learned, ReasonKind.Similar, (long?)id, "ref"), (why.Source, why.Kind, why.DocumentId, why.Identifiers!.Single()));

        // also where the text only mentions somebody else, and the next run finds the same again
        var mentions = await AddAsync(d => d.OcrText = Text(5) + "\nDie Ablesung übernimmt für uns die Elektro Muster GmbH im Haus.");
        Assert.Equal(seed.Home, (await AnalyzeAsync(mentions)).RecipientId);
        Assert.False(await RecogniseAsync(mentions));
    }

    [DbFact]
    public async Task Tags_and_project_follow_the_documents_before_but_open_no_document_to_others()
    {
        await SeedAsync();
        var club = await AddCorrespondentAsync("Turnverein Lindenhöhe");
        long owner, tag, mine, shared;
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            owner = await db.Users.Select(u => u.Id).FirstAsync();
            tag = Add(db, new Tag { Name = "Verein" });
            mine = Add(db, new Project { Name = "Sport", OwnerId = owner });
            shared = Add(db, new Project { Name = "Alle", IsCommon = true });
        }

        string Text(string what) => $"Turnverein Lindenhöhe\n{what}\nLiebes Mitglied, wir laden herzlich ein zur Versammlung in der Turnhalle am Sportplatz.";
        async Task<Document> NextAsync() => await AnalyzeAsync(await AddAsync(d => (d.OwnerId, d.OcrText) = (owner, Text("Einladung"))));
        async Task FileAsync(long project) => await AddAsync(d =>
        {
            (d.OwnerId, d.ReviewState, d.OcrText, d.CorrespondentId, d.ProjectId) = (owner, ReviewState.Reviewed, Text("Beitrag"), club, project);
            d.DocumentTags.Add(new DocumentTag { TagId = tag, CreateDate = d.CreateDate, UpdateDate = d.UpdateDate });
        });

        for (var i = 0; i < 3; i++) { await FileAsync(mine); }
        var next = await NextAsync();
        Assert.Equal((club, mine), (next.CorrespondentId!.Value, next.ProjectId!.Value));
        Assert.Equal([tag], next.DocumentTags.Select(t => t.TagId));
        var note = RecognitionNotes.Of(next)[RecognitionField.Tag(tag)]!;
        Assert.Equal((RecognitionSource.Learned, ReasonKind.Habit, 3), (note.Source, note.Kind, note.Count));

        for (var i = 0; i < 3; i++) { await FileAsync(shared); }
        Assert.Null((await NextAsync()).ProjectId);
    }

    // ----- the background service -------------------------------------------------------------------------

    [DbFact]
    public async Task The_background_service_goes_on_after_a_document_that_fails_and_then_recognises_the_inbox_again()
    {
        var seed = await SeedAsync();
        var gone = await AddAsync(d => (d.OcrState, d.OcrText, d.IsStaged, d.RelativePath) = (OcrState.Pending, null, true, "gibt-es-nicht.pdf"));
        var xml = Invoice("RE-77", InvoiceType.Invoice, ("Großhandel Nordlicht GmbH", SupplierVat), ("Elektro Muster GmbH", CompanyVat), 11.9m);
        var good = await AddInvoiceAsync(xml, OcrState.Pending);
        var waiting = await AddAsync(d => d.OcrText = Letter("Familie Mustermann\nLindenweg 12\n50667 Köln"));

        var queue = new DocumentProcessingQueue();
        using var service = new DocumentProcessingService(site.Services.GetRequiredService<IServiceScopeFactory>(), queue, NullLogger<DocumentProcessingService>.Instance);
        queue.EnqueueRecognition(waiting);
        await service.StartAsync(default);
        try
        {
            for (var i = 0; i < 300 && (await LoadAsync(waiting)).RecipientId is null; i++) { await Task.Delay(100); }
        }
        finally
        {
            await service.StopAsync(default);
        }

        Assert.Equal(OcrState.Failed, (await LoadAsync(gone)).OcrState);
        var read = await LoadAsync(good);
        Assert.Equal((OcrState.Done, seed.Company, 11.9m), (read.OcrState, read.RecipientId!.Value, read.GrossAmount!.Value));
        Assert.Equal(seed.Home, (await LoadAsync(waiting)).RecipientId);

        // a document that failed is read again when somebody asks
        using var scope = site.Services.CreateScope();
        var failed = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.SingleAsync(d => d.Id == gone);
        var actions = scope.ServiceProvider.GetRequiredService<DocumentActions>();
        Assert.True(await actions.StartRecognitionAsync(failed, default));
        Assert.False(await actions.ReadAgainAsync(failed, default)); // it is on its way
    }

    // ----- helpers ----------------------------------------------------------------------------------------

    private static string Letter(string address) => $"""
        Großhandel Nordlicht GmbH · Hafenstr. 1 · 24103 Kiel

        {address}

        Kiel, 5. Juni 2026
        Sehr geehrte Damen und Herren,
        anbei die Unterlagen zu Ihrer Bestellung.
        Mit freundlichen Grüßen
        """;

    private static byte[] Invoice(string number, InvoiceType type, (string Name, string? Vat) seller, (string Name, string? Vat) buyer, decimal gross)
    {
        var net = Math.Round(gross / 1.19m, 2);
        var invoice = InvoiceDescriptor.CreateInvoice(number, new DateTime(2026, 6, 5), CurrencyCodes.EUR);
        invoice.Type = type;
        invoice.SetSeller(seller.Name, "24103", "Kiel", "Hafenstr. 1", CountryCodes.DE);
        if (seller.Vat is not null) { invoice.AddSellerTaxRegistration(seller.Vat, TaxRegistrationSchemeID.VA); }
        invoice.SetBuyer(buyer.Name, "50829", "Köln", "Industriestr. 7", CountryCodes.DE);
        if (buyer.Vat is not null) { invoice.AddBuyerTaxRegistration(buyer.Vat, TaxRegistrationSchemeID.VA); }
        invoice.SetTotals(lineTotalAmount: net, taxBasisAmount: net, taxTotalAmount: gross - net, grandTotalAmount: gross, duePayableAmount: gross);
        using var stream = new MemoryStream();
        invoice.Save(stream, ZUGFeRDVersion.Version23, Profile.XRechnung);
        return stream.ToArray();
    }

    private string StagingRoot => site.Services.GetRequiredService<DocumentStorageService>().StagingRoot;

    private async Task<long> AddInvoiceAsync(byte[] xml, OcrState state = OcrState.Done)
    {
        var name = Guid.NewGuid().ToString("N") + ".xml";
        await File.WriteAllBytesAsync(Path.Combine(StagingRoot, name), xml);
        return await AddAsync(d => (d.OriginalFileName, d.RelativePath, d.IsStaged, d.OcrState, d.OcrText) = ("rechnung.xml", name, true, state, null));
    }

    private async Task<long> AddAsync(Action<Document> set)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var document = new Document
        {
            Token = Guid.NewGuid(), Title = "Scan", OriginalFileName = "Scan.pdf", RelativePath = string.Empty, ReviewState = ReviewState.Pending, OcrState = OcrState.Done,
            CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created,
        };
        set(document);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task UpdateAsync(long id, Action<Document> set)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = await db.Documents.SingleAsync(d => d.Id == id);
        set(document);
        document.UpdateDate = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task<Document> LoadAsync(long id)
    {
        using var scope = site.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.AsNoTracking()
            .Include(d => d.DocumentTags).Include(d => d.Correspondent).SingleAsync(d => d.Id == id);
    }

    private async Task<Document> AnalyzeAsync(long id, AnalysisOptions? options = null)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = await db.Documents.SingleAsync(d => d.Id == id);
        await scope.ServiceProvider.GetRequiredService<DocumentAnalysisService>().AnalyzeAsync(document, options ?? new AnalysisOptions(), null, default);
        await db.SaveChangesAsync();
        return await LoadAsync(id);
    }

    private async Task<bool> RecogniseAsync(long id)
    {
        using var scope = site.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DocumentRecognitionService>().RecogniseAsync(id, default);
    }

    private async Task ReadingAsync(long id, TextExtractionResult reading)
    {
        using var scope = site.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DocumentRecognitionService>().ApplyReadingAsync(id, reading, thumbnailPath: null, localFile: null, default);
    }

    private async Task ConfirmAsync(long id, string? unseen = null)
    {
        using var scope = site.Services.CreateScope();
        var document = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.SingleAsync(d => d.Id == id);
        var result = await scope.ServiceProvider.GetRequiredService<DocumentActions>().ConfirmAsync(document, null, refile: false, default, unseen is null ? null : [unseen]);
        Assert.True(result.Success, result.Error);
    }

    private async Task<long> AddCorrespondentAsync(string name)
    {
        using var scope = site.Services.CreateScope();
        return Add(scope.ServiceProvider.GetRequiredService<AppDbContext>(), new Correspondent { Name = name });
    }

    private async Task<long> AddRecipientAsync(string name, UpdateState state)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Add(db, new Recipient { Name = name });
        await db.Recipients.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdateState, state));
        return id;
    }

    private async Task SetTypeAsync(long id, UpdateState state)
    {
        using var scope = site.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentTypes.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.UpdateState, state));
    }

    private static void Note(Document document, string field, RecognitionNote note)
    {
        var notes = RecognitionNotes.Of(document);
        notes.Set(field, note);
        notes.SaveTo(document);
    }

    private static long Add<T>(AppDbContext db, T entity)
        where T : BaseEntity
    {
        entity.CreateDate = entity.UpdateDate = DateTime.UtcNow;
        db.Add(entity).Property(nameof(Document.UpdateState)).CurrentValue = UpdateState.Created;
        db.SaveChanges();
        return entity.Id;
    }

    private async Task<Seeded> SeedAsync()
    {
        if (_seeded is not null && _seededFor == site.DatabaseName)
        {
            return _seeded;
        }

        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        string Root(string name) => Directory.CreateDirectory(Path.Combine(site.DataFolder, name)).FullName;
        var (archiveRoot, companyRoot) = (Root("archiv"), Root("firma"));
        var archive = Add(db, new StorageLocation { Name = "Archiv", RootPath = archiveRoot, PathTemplate = "{Title}", IsDefault = true });
        var companyArchive = Add(db, new StorageLocation { Name = "Firma", RootPath = companyRoot, PathTemplate = "{Year}/{Title}" });
        var (companyTag, otherTag, homeTag) = (Add(db, new Tag { Name = "Firma" }), Add(db, new Tag { Name = "Immobilien" }), Add(db, new Tag { Name = "Privat" }));
        var project = Add(db, new Project { Name = "Buchhaltung", IsCommon = true });
        var company = Add(db, new Recipient
        {
            Name = "Elektro Muster GmbH", Address = "Industriestr. 7\n50829 Köln", VatIds = CompanyVat, TagIds = companyTag.ToString(), ProjectId = project, StorageLocationId = companyArchive,
        });
        var other = Add(db, new Recipient { Name = "Muster Immobilien GbR", Address = "Industriestr. 7\n50829 Köln", VatIds = OtherVat, TagIds = otherTag.ToString() });
        var home = Add(db, new Recipient
        {
            Name = "Haushalt", Kind = RecipientKind.Person, OtherNames = "Max Mustermann\nFamilie Mustermann", Address = "Lindenweg 12\n50667 Köln", TagIds = homeTag.ToString(),
        });
        var supplier = Add(db, new Correspondent { Name = "Großhandel Nordlicht" });
        var invoice = await db.DocumentTypes.Where(t => t.Name == "Rechnung").Select(t => t.Id).SingleAsync();
        var credit = await db.DocumentTypes.Where(t => t.Name == "Gutschrift").Select(t => (long?)t.Id).FirstOrDefaultAsync() ?? Add(db, new DocumentType { Name = "Gutschrift" });
        _seededFor = site.DatabaseName;
        return _seeded = new Seeded(company, other, home, companyTag, otherTag, homeTag, project, archive, companyArchive, supplier, invoice, credit, archiveRoot, companyRoot);
    }
}
