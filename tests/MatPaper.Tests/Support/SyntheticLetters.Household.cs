using System.Globalization;
using System.Text.RegularExpressions;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;

namespace MatPaper.Tests.Support;

public static partial class SyntheticLetters
{
    /// <summary>
    /// The second invented archive, to measure what the readers of the recognition find (RecognitionBenchmarkTests): a private household and two companies, two of the
    /// three at the same address, get letters of the senders above, English invoices and till receipts - and write invoices of their own. Unlike the first set every
    /// letter knows its truth: for whom it is, its date among all the others in it, what kind of paper it is, its subject and its total. The letters are put together
    /// from parts (letterhead, address, reference block, subject, body, totals, terms, footer), each with several layouts. It has a random stream of its own, so the
    /// letters above and the numbers of docs/RECOGNITION.md stay as they are.
    /// </summary>
    public static class Household
    {
        public const long Private = 1, CompanyIt = 2, CompanyHomes = 3;

        public enum RecipientCase
        {
            CompanyPlain, CompanyPlusPerson, PersonSameStreet, PersonAtOtherCompany, StreetOnly, CareOf, InvoiceVsDelivery, BodyMention, Outgoing, LetterheadLost, AddressLost, SalutationOnly,
            Receipt, EInvoiceBuyer, Lookalike, Stranger, OldForm,
        }

        /// <summary>Whether the letter itself tells the recipient (must be found), only earlier letters could (the rules stay silent), or nothing does.</summary>
        public enum Evidence { Text, LearnedOnly, None }

        public enum DateRole { Document, Due, Delivery, Period, Birth, Effective, Order, PreviousLetter, Appointment, FormVersion, Booking, Scan }

        public enum DateCase { Labelled, AfterDue, WithDelivery, OnlyDelivery, AfterBirth, BelowPeriod, Town, Alone, AfterPreviousLetter, InHeading, None }

        public sealed record DateInLetter(DateRole Role, DateTime Date, string Printed);

        public sealed record Paper
        {
            public required string Sender { get; init; }
            public required string Kind { get; init; }
            public required int Noise { get; init; }
            public required string Text { get; init; }

            /// <summary>The letter before the scan.</summary>
            public required string Clean { get; init; }
            public string? AddressBlock { get; init; }
            public InvoiceData? Invoice { get; init; }

            public required RecipientCase Case { get; init; }
            public long? RecipientId { get; init; }
            public Evidence Evidence { get; init; }
            public bool IsOutgoing { get; init; }

            public DateTime Received { get; init; }
            public DateCase DateCase { get; init; }
            public DateTime? Date { get; init; }
            public IReadOnlyList<DateInLetter> Dates { get; init; } = [];

            /// <summary>The type of a new installation the paper has, or null when none of them fits.</summary>
            public string? TypeName { get; init; }

            public string FileName { get; init; } = string.Empty;
            public bool IsNamed { get; init; }

            /// <summary>What a good title says: of every group one.</summary>
            public IReadOnlyList<string[]> TitleMust { get; init; } = [];

            /// <summary>The number of the invoice, when it is printed; a reminder names the one it is about.</summary>
            public string? Number { get; init; }

            public bool HasTotal { get; init; }
            public decimal? Gross { get; init; }
            public decimal? Net { get; init; }
            public decimal? Tax { get; init; }
        }

        private sealed record Own(long Id, string Name, string[] OtherNames, RecipientKind Kind, string Street, string City, string VatId, string TaxNumber, string Iban, string Mail);

        private static readonly Own[] Owners = MakeOwners();

        public static IReadOnlyList<RecipientProfile> Profiles { get; } = Owners.Select(o => new RecipientProfile
        {
            Id = o.Id,
            Name = o.Name,
            Kind = o.Kind,
            Names = [o.Name, .. o.OtherNames],
            Address = [o.Street, o.City],
            VatIds = o.VatId.Length > 0 ? [o.VatId] : [],
            TaxNumbers = [o.TaxNumber],
            Ibans = [o.Iban],
            Emails = [o.Mail],
        }).ToList();

        /// <summary>The types of a new installation (Data/AppDbContext.cs).</summary>
        public static IReadOnlyList<NamedCandidate> Types { get; } =
            new[] { "Rechnung", "Angebot", "Anfrage", "Auftragsbestätigung", "Lieferschein", "Vertrag", "Mahnung", "Kontoauszug", "Bescheid", "Sonstiges" }
                .Select((name, i) => new NamedCandidate(i + 1, name)).ToList();

        private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

        private static Own[] MakeOwners()
        {
            var r = new Random(815);
            return
            [
                new(Private, "Max Mustermann", ["Erika Mustermann", "Familie Mustermann"], RecipientKind.Person, "Lindenweg 12", "50667 Köln", "", "214/5071/3388", OwnIban, "max.mustermann@web.de"),
                new(CompanyIt, "Mustermann IT GmbH", ["Mustermann IT"], RecipientKind.Company, "Lindenweg 12", "50667 Köln", MakeValidVat(r), "215/5822/1417", MakeIban(r), "@mustermann-it.de"),
                new(CompanyHomes, "Domstadt Immobilien UG (haftungsbeschränkt)", ["Domstadt Immobilien"], RecipientKind.Company, "Hafenstraße 8", "50678 Köln", MakeValidVat(r), "219/5760/0925", MakeIban(r), "@domstadt-immobilien.de"),
            ];
        }

        // ----- the letters --------------------------------------------------------------------------

        private static readonly (RecipientCase Case, int Share)[] Shares =
        [
            (RecipientCase.CompanyPlain, 10), (RecipientCase.CompanyPlusPerson, 8), (RecipientCase.PersonSameStreet, 14), (RecipientCase.PersonAtOtherCompany, 3), (RecipientCase.StreetOnly, 3), (RecipientCase.CareOf, 3),
            (RecipientCase.InvoiceVsDelivery, 4), (RecipientCase.BodyMention, 3), (RecipientCase.Outgoing, 6), (RecipientCase.LetterheadLost, 3), (RecipientCase.AddressLost, 6), (RecipientCase.SalutationOnly, 3),
            (RecipientCase.Receipt, 5), (RecipientCase.EInvoiceBuyer, 4), (RecipientCase.Lookalike, 3), (RecipientCase.Stranger, 3), (RecipientCase.OldForm, 4),
        ];

        /// <summary><paramref name="count"/> letters, the noise levels in turn (0 born digital, 1 good scan, 2 poor scan), or all of one level.</summary>
        public static List<Paper> Papers(int seed, int count, int? noise = null)
        {
            var r = new Random(seed);
            var cases = Shares.SelectMany(s => Enumerable.Repeat(s.Case, s.Share)).ToArray();
            return Enumerable.Range(0, count).Select(i => Write(cases[r.Next(cases.Length)], noise ?? i % 3, r)).ToList();
        }

        /// <summary>One letter of a case.</summary>
        public static Paper Write(RecipientCase recipientCase, int noise, Random r) => recipientCase switch
        {
            RecipientCase.Receipt => TillReceipt(noise, r),
            RecipientCase.EInvoiceBuyer => EInvoice(noise, r),
            RecipientCase.CompanyPlain when r.Next(3) == 0 => EnglishInvoice(noise, r),
            _ => new Draft(recipientCase, noise, r).Finish(),
        };

        private static Own Company(Random r) => Owners[r.Next(1, 3)];

        private sealed record Kind(string Name, string? Type, string[] Families, string[] Subjects, bool HasTotal);

        // {n} = number, {m} = month of the paper, {y} = year; families = who writes such a paper
        private static readonly Kind[] Kinds =
        [
            new("invoice", "Rechnung", ["telco", "utility", "craft", "shop", "insurance", "club", "doctor"],
                ["Rechnung Nr. {n}", "Rechnung {n}", "RECHNUNG", "Ihre Rechnung {m}", "Rechnung", "Schlussrechnung Nr. {n}", "Ihre Mobilfunkrechnung für {m}", "Abschlagsrechnung {n}", "Beitragsrechnung {y}", "Rechnungs-Nr. {n}", "Sammelrechnung {n} für {m}"], true),
            new("reminder", "Mahnung", ["telco", "utility", "craft", "shop", "public"],
                ["Mahnung", "1. Mahnung zur Rechnung {n}", "Zahlungserinnerung", "Zahlungserinnerung zu unserer Rechnung {n}", "2. Mahnung", "Letzte Mahnung - Rechnung {n}"], true),
            new("statement", "Kontoauszug", ["bank"], ["Kontoauszug Nr. {n}", "Kontoauszug {m}", "Ihr Kontoauszug", "Depotauszug {n}", "Kreditkartenabrechnung {m}"], false),
            new("notice", "Bescheid", ["public"], ["Bescheid über Grundbesitzabgaben {y}", "Grundsteuerbescheid {y}", "Gebührenbescheid", "Einkommensteuerbescheid für {y}", "Änderungsbescheid"], false),
            new("offer", "Angebot", ["craft", "shop"], ["Angebot Nr. {n}", "Angebot {n}", "Kostenvoranschlag", "Unser Angebot {n} - Badsanierung"], true),
            new("confirmation", "Auftragsbestätigung", ["craft", "shop", "telco"], ["Auftragsbestätigung {n}", "Auftragsbestätigung", "Bestellbestätigung {n}"], true),
            new("delivery", "Lieferschein", ["shop"], ["Lieferschein Nr. {n}", "Lieferschein {n}"], false),
            new("contract", "Vertrag", ["telco", "insurance", "housing", "club"], ["Mietvertrag", "Versicherungsschein zur Hausratversicherung", "Nachtrag zum Versicherungsschein", "Wartungsvertrag Heizung", "Vertrag über die Nutzung eines Stellplatzes"], false),
            new("cancellation", null, ["telco", "insurance", "club"], ["Kündigungsbestätigung", "Bestätigung Ihrer Kündigung", "Kündigung Ihres Vertrags"], false),
            new("information", null, ["utility", "insurance", "bank", "health", "housing", "club"],
                ["Preisanpassung zum Jahreswechsel", "Änderung unserer Allgemeinen Geschäftsbedingungen", "Einladung zur Mitgliederversammlung", "Wichtige Informationen zu Ihrem Zugang", "Wartungsarbeiten am Hausanschluss"], false),
        ];

        /// <summary>One German letter while it is written: every part adds its lines, and what is true about them.</summary>
        private sealed class Draft
        {
            private readonly Random _r;
            private readonly int _noise;
            private readonly RecipientCase _case;
            private readonly Kind _kind;
            private readonly Sender _sender;
            private readonly string _senderName;
            private readonly Own _owner;
            private readonly DateTime _received, _date;
            private readonly DateCase _dateCase;
            private readonly string _number;
            private readonly List<string> _lines = [];
            private readonly List<DateInLetter> _dates = [];
            private readonly int _style;
            private string[] _address = [];
            private long? _recipient;
            private Evidence _evidence = Evidence.Text;
            private bool _isDebited;
            private decimal? _gross, _net, _tax;
            private string _subject = string.Empty;

            public Draft(RecipientCase recipientCase, int noise, Random r)
            {
                (_r, _noise, _case) = (r, noise, recipientCase);
                _owner = recipientCase switch
                {
                    RecipientCase.PersonSameStreet or RecipientCase.Lookalike or RecipientCase.PersonAtOtherCompany or RecipientCase.SalutationOnly => Owners[0],
                    RecipientCase.BodyMention => Owners[2],
                    RecipientCase.CompanyPlain or RecipientCase.CompanyPlusPerson or RecipientCase.Outgoing or RecipientCase.OldForm => Company(r),
                    _ => Owners[r.Next(Owners.Length)],
                };
                var kinds = recipientCase switch
                {
                    RecipientCase.Outgoing => Kinds.Where(k => k.Name is "invoice" or "offer" or "reminder"),
                    RecipientCase.InvoiceVsDelivery => Kinds.Where(k => k.Name is "invoice" or "confirmation"),
                    RecipientCase.BodyMention => Kinds.Where(k => k.Families.Contains("housing")),
                    RecipientCase.AddressLost => Kinds.Where(k => k.Name is "invoice"),
                    _ => Kinds,
                };
                var pool = kinds.SelectMany(k => Enumerable.Repeat(k, k.Name == "invoice" ? 6 : k.Name is "statement" or "notice" or "reminder" ? 2 : 1)).ToArray();
                _kind = pool[r.Next(pool.Length)];
                var senders = Senders().Where(s => _kind.Families.Contains(s.Family) && (s.Family is not ("health" or "doctor" or "club") || _owner.Id == Private)
                    && (recipientCase != RecipientCase.InvoiceVsDelivery || s.Family == "shop") && (recipientCase != RecipientCase.BodyMention || s.Family == "housing")).ToArray();
                _sender = senders.Length > 0 ? senders[r.Next(senders.Length)] : Senders().First(s => _kind.Families.Contains(s.Family));
                _senderName = recipientCase == RecipientCase.Lookalike ? "Mustermann Bau GmbH" : _sender.Name;

                _received = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(r.Next(680));
                _date = _received.AddDays(-r.Next(0, 31));
                var dateCases = Enum.GetValues<DateCase>().Where(c => c != DateCase.OnlyDelivery || _kind.Name is "invoice").Append(DateCase.Labelled).Append(DateCase.Labelled).Append(DateCase.Labelled).Append(DateCase.Town).Append(DateCase.WithDelivery).ToArray();
                _dateCase = dateCases[r.Next(dateCases.Length)];
                _style = r.Next(10) switch { < 5 => 0, 5 => 1, 6 => 2, 7 => 3, 8 => 4, _ => r.Next(5, 7) };
                _number = r.Next(5) switch
                {
                    0 => $"{_date.Year}-{Digits(r, 4)}",
                    1 => $"RE-{Digits(r, 5)}",
                    2 => Digits(r, 10),
                    3 => $"{Digits(r, 3)}/{_date.Year}",
                    _ => Digits(r, 6),
                };
            }

            public Paper Finish()
            {
                Address();
                var letterhead = Letterhead();
                var reference = ReferenceBlock();
                Compose(letterhead, reference);
                Salutation();
                Body();
                Footer();

                var clean = string.Join('\n', _lines);
                var isNamed = _r.Next(4) == 0;
                var must = TitleMust();
                return new Paper
                {
                    Sender = _senderName,
                    Kind = _kind.Name,
                    Noise = _noise,
                    Text = Scan(clean, _noise, _r),
                    Clean = clean,
                    AddressBlock = _address.Length > 0 && _r.Next(2) == 0 ? Scan(string.Join('\n', _address), Math.Min(_noise, 1), _r).TrimEnd('\n') : null,
                    Case = _case,
                    RecipientId = _recipient,
                    Evidence = _evidence,
                    IsOutgoing = _case == RecipientCase.Outgoing,
                    Received = _received,
                    DateCase = _dateCase,
                    Date = _dateCase == DateCase.None ? null : _date,
                    Dates = _dates,
                    TypeName = _kind.Type,
                    FileName = isNamed ? NamedFile() : MachineName(_received, _r),
                    IsNamed = isNamed,
                    TitleMust = must,
                    Number = _kind.Name is "invoice" or "reminder" && clean.Contains(_number) ? _number : null,
                    HasTotal = _kind.HasTotal,
                    Gross = _gross,
                    Net = _net,
                    Tax = _tax,
                };
            }

            private string NamedFile() => _r.Next(3) switch
            {
                0 => $"{_kind.Type ?? "Brief"} {_senderName.Split(' ')[0]} {_date.ToString("MMMM", German)}",
                1 => $"{_kind.Type ?? "Schreiben"}_{_number.Replace('/', '-')}",
                _ => $"{_senderName.Split(' ')[0]} {_date.Year}",
            };

            // ----- who it is to -------------------------------------------------------------------------

            private void Address()
            {
                var r = _r;
                _recipient = _owner.Id;
                var person = Pick(r, "Max Mustermann", "Erika Mustermann");
                var title = person.StartsWith("Max") ? "Herrn" : "Frau";
                string[] Plain(Own o) => o.Id == Private
                    ? Pick(r, "a", "b", "c") switch { "a" => [person, o.Street, o.City], "b" => [title, person, o.Street, o.City], _ => ["Familie Mustermann", o.Street, o.City] }
                    : [o.Name, o.Street, o.City];

                switch (_case)
                {
                    case RecipientCase.CompanyPlusPerson:
                        _address = r.Next(4) switch
                        {
                            0 => [_owner.Name, $"{title} {person}", _owner.Street, _owner.City],
                            1 => [person, _owner.Name, _owner.Street, _owner.City],
                            2 => [_owner.Name, $"z. Hd. {title} {person}", _owner.Street, _owner.City],
                            _ => ["Firma", _owner.Name, "Buchhaltung", _owner.Street, _owner.City],
                        };
                        break;
                    case RecipientCase.PersonAtOtherCompany:
                        _address = [person, Owners[2].Street, Owners[2].City];
                        _evidence = Evidence.LearnedOnly;
                        break;
                    case RecipientCase.StreetOnly:
                        _address = [Owners[0].Street, Owners[0].City];
                        _recipient = r.Next(2) == 0 ? Private : CompanyIt;
                        _evidence = Evidence.LearnedOnly;
                        break;
                    case RecipientCase.CareOf:
                        var isPerson = r.Next(2) == 0;
                        _recipient = isPerson ? Private : CompanyHomes;
                        _address = isPerson ? [person, "c/o " + Owners[2].Name, Owners[2].Street, Owners[2].City] : [Owners[2].Name, "c/o " + person, Owners[0].Street, Owners[0].City];
                        break;
                    case RecipientCase.InvoiceVsDelivery:
                        _address = Plain(_owner);
                        break;
                    case RecipientCase.Outgoing:
                        _address = Pick(r, "a", "b") == "a" ? ["Bäckerei Krume GmbH", "Backgasse 4", "53111 Bonn"] : ["Petra Beispiel", "Rosenweg 77", "51065 Köln"];
                        break;
                    case RecipientCase.AddressLost:
                        _recipient = r.Next(2) == 0 ? CompanyIt : CompanyHomes;
                        _evidence = r.Next(3) == 0 ? Evidence.LearnedOnly : Evidence.Text;
                        break;
                    case RecipientCase.SalutationOnly:
                        _recipient = null;
                        _evidence = Evidence.None;
                        break;
                    case RecipientCase.Stranger:
                        _address = ["Familie Schmidt", "Lindenweg 14", "50667 Köln"];
                        _recipient = null;
                        _evidence = Evidence.None;
                        break;
                    case RecipientCase.OldForm:
                        _address = _owner.Id == CompanyIt ? [r.Next(2) == 0 ? "Mustermann IT" : "MUSTERMANN IT GMBH", "Lindenweg 12, 50667 Koeln"] : ["Domstadt Immobilien UG", "Hafenstrasse 8, 50678 Koeln"];
                        break;
                    default:
                        _address = Plain(_owner);
                        break;
                }
            }

            // ----- the head -----------------------------------------------------------------------------

            private List<string> Letterhead()
            {
                if (_case == RecipientCase.LetterheadLost) { return []; }

                var (name, street, city, domain) = _case == RecipientCase.Outgoing ? (_owner.Name, _owner.Street, _owner.City, _owner.Mail.TrimStart('@')) : (_senderName, _sender.Street, _sender.City, _sender.Domain);
                return _r.Next(4) switch
                {
                    0 => [$"{name} · {street} · {city}"],
                    1 => [name, $"{street}, {city}", $"Tel. 0221 {Digits(_r, 6)} · info@{domain}"],
                    2 => [name, $"{name} · {street} · {city}"],
                    _ => [name, street, city, $"Telefon 0{Digits(_r, 4)} {Digits(_r, 5)}", $"www.{domain}"],
                };
            }

            /// <summary>The labels of the reference block with their values: the own date among numbers and other dates, as the case wants it.</summary>
            private List<(string Label, string Value)> ReferenceBlock()
            {
                var block = new List<(string, string)>();
                var reference = _kind.Name switch { "statement" => "Kontonummer", "reminder" or "invoice" => Pick(_r, "Kundennummer", "Kunden-Nr.", "Kd.-Nr."), "notice" => "Kassenzeichen", _ => Pick(_r, "Kundennummer", "Vertragsnummer", "Unser Zeichen") };
                block.Add((reference, _case == RecipientCase.AddressLost || _r.Next(2) == 0 ? CustomerNumber() : Digits(_r, 6)));
                if (_kind.Name == "invoice" && _r.Next(3) > 0) { block.Add((Pick(_r, "Rechnungsnummer", "Rechnungs-Nr.", "Rechnungsnr.", "Beleg-Nr."), _number)); }
                if (_case == RecipientCase.AddressLost && _evidence == Evidence.Text && _r.Next(2) == 0) { block.Add(("Ihre USt-IdNr.", Owners[_recipient!.Value - 1].VatId)); }
                else if (_case == RecipientCase.AddressLost && _evidence == Evidence.Text) { _isDebited = true; }

                var label = _kind.Name switch
                {
                    "invoice" => Pick(_r, "Rechnungsdatum", "Rechnungsdatum", "Datum", "Rg.-Datum", "Belegdatum", "Ausstellungsdatum", "Datum der Rechnung"),
                    "statement" => Pick(_r, "Auszugsdatum", "Erstellt am", "Datum"),
                    "offer" => Pick(_r, "Angebotsdatum", "Datum"),
                    "delivery" => Pick(_r, "Lieferscheindatum", "Datum"),
                    "notice" => Pick(_r, "Datum", "Bescheiddatum"),
                    _ => "Datum",
                };
                var due = _date.AddDays(Pick(_r, "14", "30") == "14" ? 14 : 30);
                switch (_dateCase)
                {
                    case DateCase.Labelled:
                        block.Insert(_r.Next(block.Count + 1), (label, Print(DateRole.Document, _date)));
                        break;
                    case DateCase.AfterDue:
                        block.Add((Pick(_r, "Fällig am", "Zahlbar bis", "Fälligkeitsdatum"), Print(DateRole.Due, due)));
                        block.Add((label, Print(DateRole.Document, _date)));
                        break;
                    case DateCase.WithDelivery:
                        var delivery = _date.AddDays(-_r.Next(1, 20));
                        block.Add((Pick(_r, "Lieferdatum", "Leistungsdatum", "Bestelldatum", "Auftragsdatum"), Print(DateRole.Delivery, delivery)));
                        block.Add((label, Print(DateRole.Document, _date)));
                        break;
                    case DateCase.OnlyDelivery:
                        block.Add((Pick(_r, "Lieferdatum", "Leistungsdatum"), Print(DateRole.Document, _date)));
                        break;
                    case DateCase.AfterBirth:
                        block.Insert(0, (Pick(_r, "Geburtsdatum", "geb. am", "Patient geb."), Print(DateRole.Birth, new DateTime(1955 + _r.Next(60), _r.Next(1, 13), _r.Next(1, 29), 0, 0, 0, DateTimeKind.Utc))));
                        block.Add((label, Print(DateRole.Document, _date)));
                        break;
                    case DateCase.BelowPeriod:
                        var month = new DateTime(_date.Year, _date.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-1);
                        block.Insert(0, (Pick(_r, "Abrechnungszeitraum", "Leistungszeitraum", "Zeitraum"), Print(DateRole.Period, month) + Pick(_r, " - ", " bis ", "–") + Print(DateRole.Period, month.AddMonths(1).AddDays(-1))));
                        block.Add((label, Print(DateRole.Document, _date)));
                        break;
                    case DateCase.AfterPreviousLetter:
                        block.Insert(0, (Pick(_r, "Ihr Schreiben vom", "Ihre Nachricht vom"), Print(DateRole.PreviousLetter, _date.AddDays(-_r.Next(5, 60)))));
                        block.Add((label, Print(DateRole.Document, _date)));
                        break;
                }

                return block;
            }

            private string CustomerNumber() => Digits(new Random((int)(_sender.Id * 100 + (_recipient ?? 0))), 8);

            private void Compose(List<string> letterhead, List<(string Label, string Value)> block)
            {
                _lines.AddRange(letterhead);
                var address = _address.ToList();
                if (_case == RecipientCase.InvoiceVsDelivery)
                {
                    var other = _owner.Id == Private ? Owners[2] : Owners[0];
                    string[] delivery = [other.Name, other.Street, other.City];
                    address = _r.Next(2) == 0 ? ["Rechnungsadresse:", .. address, "Lieferadresse:", .. delivery] : ["Lieferanschrift", .. delivery, "Rechnungsanschrift", .. address];
                }

                var layout = _r.Next(6);
                if (layout == 0 && block.Count <= 4 && address.Count >= 2)
                {
                    // drawn row by row: address and reference block side by side end up in one line
                    for (var i = 0; i < Math.Max(address.Count, block.Count); i++)
                    {
                        _lines.Add(string.Join(' ', new[] { i < address.Count ? address[i] : "", i < block.Count ? $"{block[i].Label}: {block[i].Value}" : "" }.Where(p => p.Length > 0)));
                    }
                }
                else
                {
                    _lines.AddRange(address);
                    switch (layout)
                    {
                        case 1: // a table: the labels in one line, the values in the next
                            _lines.Add(string.Join(_r.Next(2) == 0 ? "   " : " ", block.Select(b => b.Label)));
                            _lines.Add(string.Join(_r.Next(2) == 0 ? "   " : " ", block.Select(b => b.Value)));
                            break;
                        case 2: // drawn column by column
                            _lines.AddRange(block.Select(b => b.Label));
                            _lines.AddRange(block.Select(b => b.Value));
                            break;
                        case 3: // two pairs in a line
                            _lines.AddRange(block.Chunk(2).Select(pair => string.Join("      ", pair.Select(b => $"{b.Label} {b.Value}"))));
                            break;
                        default:
                            _lines.AddRange(block.Select(b => $"{b.Label}{Pick(_r, ": ", " ")}{b.Value}"));
                            break;
                    }
                }

                if (_dateCase == DateCase.Town)
                {
                    var town = _case == RecipientCase.Outgoing ? "Köln" : CityName(_sender);
                    _lines.Add($"{town}, {Pick(_r, "", "den ")}{Print(DateRole.Document, _date)}");
                }
                else if (_dateCase == DateCase.Alone)
                {
                    _lines.Add(Print(DateRole.Document, _date));
                }

                // "Zahlungserinnerung zu unserer Rechnung 4711 vom ..." has the date of the invoice, so a dated heading names only itself
                var subjects = _dateCase == DateCase.InHeading ? _kind.Subjects.Where(s => !AboutAnother.IsMatch(s)).DefaultIfEmpty(_kind.Subjects[0]).ToArray() : _kind.Subjects;
                _subject = Pick(_r, subjects).Replace("{n}", _number).Replace("{m}", _r.Next(2) == 0 ? _date.ToString("MMMM yyyy", German) : _date.ToString("MM/yyyy", German)).Replace("{y}", _date.Year.ToString());
                if (_dateCase == DateCase.InHeading)
                {
                    _subject += $" vom {Print(DateRole.Document, _date)}";
                }

                if (_isSubjectBelow = _r.Next(8) == 0 && !_subject.StartsWith("RECH")) { return; }
                _lines.Add(_r.Next(8) == 0 ? "Betreff: " + _subject : _subject);
            }

            private static readonly Regex AboutAnother = new(@"\b(?:zu|zum|zur|über|Ihre[rs]|unserer)\b| - ");

            private bool _isSubjectBelow;

            private void Salutation()
            {
                _lines.Add(_case == RecipientCase.SalutationOnly ? "Sehr geehrter Herr Mustermann," : Pick(_r, "Sehr geehrte Damen und Herren,", "Guten Tag,", "Sehr geehrte Kundin, sehr geehrter Kunde,"));
                if (_isSubjectBelow) { _lines.Add(_subject); }
            }

            // ----- the body -----------------------------------------------------------------------------

            private void Body()
            {
                var r = _r;
                switch (_kind.Name)
                {
                    case "invoice":
                        _lines.Add(Pick(r, "für unsere Leistungen erlauben wir uns zu berechnen:", "hiermit stellen wir Ihnen folgende Positionen in Rechnung:", "vielen Dank für Ihren Auftrag. Wir berechnen Ihnen:", "hier ist Ihre Rechnung."));
                        Positions();
                        Totals("Rechnungsbetrag", "Gesamtbetrag", "Gesamtsumme", "Endbetrag", "Zu zahlender Betrag", "Summe brutto", "Gesamt");
                        Terms();
                        break;
                    case "offer":
                        _lines.Add($"vielen Dank für Ihre Anfrage vom {Print(DateRole.PreviousLetter, _date.AddDays(-r.Next(2, 20)))}. Gerne bieten wir Ihnen an:");
                        Positions();
                        Totals("Angebotssumme", "Gesamtbetrag", "Gesamtsumme brutto", "Endsumme");
                        _lines.Add($"Das Angebot ist gültig bis {Print(DateRole.Effective, _date.AddDays(30))}. Es gelten unsere Geschäftsbedingungen, Stand {Print(DateRole.FormVersion, _date.AddDays(-r.Next(200, 900)))}.");
                        break;
                    case "confirmation":
                        _lines.Add($"wir bestätigen Ihren Auftrag vom {Print(DateRole.Order, _date.AddDays(-r.Next(1, 9)))} wie folgt:");
                        Positions();
                        Totals("Auftragssumme", "Gesamtbetrag", "Gesamt");
                        _lines.Add("Die Rechnung erhalten Sie mit der Lieferung.");
                        break;
                    case "delivery":
                        _lines.Add($"zu Ihrer Bestellung {Digits(r, 7)} vom {Print(DateRole.Order, _date.AddDays(-r.Next(1, 9)))} liefern wir:");
                        _lines.Add("Pos. Menge Artikel");
                        for (var i = 1; i <= r.Next(1, 4); i++) { _lines.Add($"{i} {r.Next(1, 9)} Stück {Pick(r, ShopItems(_sender))}"); }
                        _lines.Add("Ware ordnungsgemäß erhalten: ____________________");
                        _lines.Add("Eine Rechnung folgt separat.");
                        break;
                    case "reminder":
                        Reminder();
                        break;
                    case "statement":
                        Statement();
                        break;
                    case "notice":
                        _lines.Add($"für das Jahr {_date.Year} werden folgende Abgaben festgesetzt:");
                        _lines.Add($"Grundsteuer B    {Amount(r, 90, 600)} €");
                        _lines.Add($"Der Betrag ist fällig in Teilbeträgen zum 15.02., 15.05., 15.08. und 15.11. je {Amount(r, 20, 150)} €.");
                        _lines.Add("Rechtsbehelfsbelehrung: Gegen diesen Bescheid kann innerhalb eines Monats nach Bekanntgabe Widerspruch erhoben werden.");
                        break;
                    case "contract":
                        _lines.Add($"Beginn: {Print(DateRole.Effective, _date.AddDays(r.Next(-20, 60)))}. Die Laufzeit beträgt zwölf Monate und verlängert sich, wenn der Vertrag nicht gekündigt wird.");
                        _lines.Add("Es gelten die beigefügten Bedingungen. Änderungen dieses Vertrages bedürfen der Schriftform.");
                        if (r.Next(2) == 0) { _lines.Add($"Die erste Rechnung über {Amount(r, 10, 90)} € erhalten Sie gesondert."); }
                        break;
                    case "cancellation":
                        _lines.Add($"wir bestätigen Ihre Kündigung. Ihr Vertrag endet am {Print(DateRole.Effective, _date.AddDays(r.Next(20, 90)))}. Die letzte Rechnung geht Ihnen gesondert zu.");
                        break;
                    default:
                        _lines.Add($"zum {Print(DateRole.Effective, _date.AddDays(r.Next(5, 90)))} gibt es Neuigkeiten. {Pick(r, "Der Arbeitspreis beträgt künftig 0,32 € je kWh, der Grundpreis 12,40 € im Monat.", "Ihre Vertragsunterlagen finden Sie im Kundenportal.", "Wir freuen uns auf Ihr Kommen am Montag um 19:30 Uhr.")}");
                        _lines.Add("Bei Fragen zu Ihrer Rechnung oder Ihrem Vertrag sind wir gerne für Sie da.");
                        break;
                }
            }

            private readonly List<decimal> _positions = [];

            private void Positions()
            {
                var r = _r;
                if (r.Next(2) == 0) { _lines.Add("Pos. Bezeichnung Menge Einzelpreis Gesamtpreis"); }
                var items = _sender.Family == "shop" ? ShopItems(_sender) : ["Arbeitszeit Geselle", "Material laut Aufstellung", "Anfahrt", "Monatlicher Grundpreis", "Entsorgung", "Wartung der Anlage", "Beitrag", "Zusatzoption Sicherheit"];
                var count = r.Next(1, 5);
                for (var i = 1; i <= count; i++)
                {
                    var quantity = r.Next(1, 4);
                    var price = Math.Round((decimal)(3 + r.NextDouble() * 180), 2);
                    _positions.Add(quantity * price);
                    _lines.Add(r.Next(3) switch
                    {
                        0 => $"{i} {Pick(r, items)} {quantity} {Show(price)} {Show(quantity * price)}",
                        1 => $"{Pick(r, items)}    {Show(quantity * price)} €",
                        _ => $"{Print(DateRole.Booking, _date.AddDays(-r.Next(1, 25)))} {Pick(r, items)} {quantity},00 Std. {Show(price)} € {Show(quantity * price)} €",
                    });
                }
            }

            /// <summary>Net, tax and total as invoices set them; the words of the total are the ones given.</summary>
            private void Totals(params string[] words)
            {
                var r = _r;
                var net = _positions.Sum();
                var tax = Math.Round(net * 0.19m, 2, MidpointRounding.AwayFromZero);
                var word = Pick(r, words);
                (_gross, _net, _tax) = (net + tax, net, tax);
                var netWord = Pick(r, "Nettobetrag", "Zwischensumme netto", "Summe netto", "Netto");
                var taxWord = Pick(r, "zzgl. 19 % MwSt.", "USt 19,00 %", "19 % Umsatzsteuer", "Mehrwertsteuer 19%");
                string Euro(decimal v) => Pick(r, "a", "a", "b") == "a" ? Show(v) + " €" : "EUR " + Show(v);
                switch (r.Next(8))
                {
                    case 0:
                        _lines.Add($"{word}    {Euro(net + tax)}");
                        _lines.Add($"darin enthaltene MwSt. 19 %: {Euro(tax)}");
                        break;
                    case 1:
                        _lines.Add($"{word} inkl. 19 % MwSt. {Euro(net + tax)}");
                        (_net, _tax) = (null, null);
                        break;
                    case 2: // the columns one after the other
                        _lines.AddRange([netWord, taxWord, word, Euro(net), Euro(tax), Euro(net + tax)]);
                        break;
                    case 3:
                        _lines.Add("Netto MwSt. Brutto");
                        _lines.Add($"{Euro(net)} {Euro(tax)} {Euro(net + tax)}");
                        break;
                    case 4: // two rates
                        var low = Math.Round((decimal)(5 + r.NextDouble() * 40), 2);
                        var lowTax = Math.Round(low * 0.07m, 2, MidpointRounding.AwayFromZero);
                        (_gross, _net, _tax) = (net + tax + low + lowTax, net + low, tax + lowTax);
                        _lines.Add($"Summe netto {Euro(net + low)}");
                        _lines.Add($"MwSt. 19 % auf {Show(net)} € {Euro(tax)}");
                        _lines.Add($"MwSt. 7 % auf {Show(low)} € {Euro(lowTax)}");
                        _lines.Add($"{word} {Euro(_gross.Value)}");
                        break;
                    case 5: // no tax
                        (_gross, _net, _tax) = (net, null, null);
                        _lines.Add($"{word} {Euro(net)}");
                        _lines.Add("Gemäß § 19 UStG wird keine Umsatzsteuer berechnet.");
                        break;
                    default:
                        _lines.Add($"{netWord} {Euro(net)}");
                        _lines.Add($"{taxWord} {Euro(tax)}");
                        _lines.Add($"{word} {Euro(net + tax)}");
                        break;
                }
            }

            private void Terms()
            {
                var r = _r;
                var due = _date.AddDays(14);
                if (_isDebited || (_evidence == Evidence.Text && _case is RecipientCase.PersonSameStreet or RecipientCase.CompanyPlain && r.Next(3) == 0))
                {
                    _lines.Add($"Der Betrag wird am {Print(DateRole.Due, due)} von Ihrem Konto {Owners[_recipient!.Value - 1].Iban} abgebucht.");
                    return;
                }

                var iban = _case == RecipientCase.Outgoing ? _owner.Iban : _sender.Iban;
                _lines.Add(r.Next(4) switch
                {
                    0 => $"Bitte überweisen Sie den Betrag bis zum {Print(DateRole.Due, due)} auf unser Konto IBAN {iban}.",
                    1 => $"Zahlbar innerhalb von 14 Tagen ohne Abzug auf IBAN {iban}.",
                    2 => $"Bei Zahlung innerhalb von 8 Tagen gewähren wir 2 % Skonto, das sind {Show(Math.Round(_gross!.Value * 0.02m, 2))} €. IBAN {iban}",
                    _ => $"Fällig am {Print(DateRole.Due, due)}. Bankverbindung: IBAN {iban}",
                });
            }

            private void Reminder()
            {
                var r = _r;
                _gross = Math.Round((decimal)(20 + r.NextDouble() * 400), 2);
                var invoiced = _date.AddDays(-r.Next(25, 70));
                if (r.Next(2) == 0)
                {
                    _lines.Add($"unsere Rechnung {_number} vom {Print(DateRole.PreviousLetter, invoiced)} ist noch nicht ausgeglichen.");
                    _lines.Add($"Offener Betrag: {Show(_gross.Value)} €");
                }
                else
                {
                    _lines.Add("folgende Forderung ist noch offen:");
                    _lines.Add("Rechnungsnummer Rechnungsdatum Fälligkeit Betrag");
                    _lines.Add($"{_number} {Print(DateRole.PreviousLetter, invoiced)} {Print(DateRole.Due, invoiced.AddDays(14))} {Show(_gross.Value)}");
                    _lines.Add($"Zu zahlen {Show(_gross.Value)} EUR");
                }

                _lines.Add($"Bitte zahlen Sie bis zum {Print(DateRole.Due, _date.AddDays(10))}. Sollten Sie bereits gezahlt haben, betrachten Sie dieses Schreiben als gegenstandslos.");
            }

            private void Statement()
            {
                var r = _r;
                _lines.Add($"Alter Kontostand {Amount(r, 100, 9000)} € H");
                _lines.Add("Datum Buchungstext Betrag");
                for (var i = 0; i < r.Next(2, 6); i++)
                {
                    _lines.Add($"{Print(DateRole.Booking, _date.AddDays(-r.Next(1, 28)))} {Pick(r, "Lastschrift Rechnung " + Digits(r, 6) + " Funknetz Mobil AG", "Gehalt", "Kartenzahlung Supermarkt", "Dauerauftrag Miete", "Rechnung " + Digits(r, 5) + " Elektro Funke")} {Pick(r, "-", "")}{Amount(r, 5, 900)}");
                }

                _lines.Add($"Neuer Kontostand {Amount(r, 100, 9000)} € H");
            }

            private void Footer()
            {
                if (_case == RecipientCase.BodyMention) { _lines.Add("Objekt: Wohnung Lindenweg 12, 50667 Köln"); }
                if (_case == RecipientCase.Outgoing)
                {
                    _lines.Add($"{_owner.Name} · {_owner.Street} · {_owner.City} · USt-IdNr. {_owner.VatId} · IBAN {_owner.Iban}");
                    return;
                }

                if (_case == RecipientCase.LetterheadLost) { return; }
                _lines.Add($"{_senderName} · {_sender.Street} · {_sender.City} · Geschäftsführung: {_sender.Person} · HRB {Digits(_r, 5)}");
                _lines.Add($"USt-IdNr. {_sender.VatId} · Bankverbindung IBAN {_sender.Iban}");
            }

            private IReadOnlyList<string[]> TitleMust()
            {
                // the bare name of the type, and neither a number nor a date anywhere: nothing a title could be made of
                if (_dateCase == DateCase.None && !_subject.Any(char.IsDigit) && _kind.Name is not "information" and not "cancellation" && !_subject.Contains(' ') && !_lines.Any(l => l != _subject && l.Contains(_number))) { return []; }

                var must = new List<string[]>();
                var words = _subject.Split(' ', '-').Where(w => w.Length >= 4 && w.All(char.IsLetter) && char.IsUpper(w[0]) && PrintedMonth(w) is null).ToArray();
                must.Add(_kind.Type is { } type ? [.. words, type] : words);
                if (_subject.Contains(_number)) { must.Add([_number]); }
                else if (_kind.Name == "invoice" && !_subject.Any(char.IsDigit)) { must.Add([_number, _date.ToString("MMMM", German), .. words.Skip(1)]); }
                return must;
            }

            private string Print(DateRole role, DateTime date)
            {
                var printed = PrintGerman(date, _style);
                _dates.Add(new DateInLetter(role, date, printed));
                return printed;
            }
        }

        // ----- papers without a letter ------------------------------------------------------------------

        private static Paper TillReceipt(int noise, Random r)
        {
            var received = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(r.Next(680));
            var date = received.AddDays(-r.Next(0, 6));
            var gross = Math.Round((decimal)(3 + r.NextDouble() * 90), 2);
            var tax = Math.Round(gross - gross / 1.19m, 2, MidpointRounding.AwayFromZero);
            var printed = PrintGerman(date, r.Next(2));
            var shop = Pick(r, "Supermarkt Frischkorb", "Drogerie Seifenblase", "Baumarkt Holzwurm GmbH", "Tankstelle Nordring");
            var clean = $"""
                {shop}
                {Pick(r, "Hauptstraße 12", "Nordring 200")}
                50733 Köln
                Tel. 0221/{Digits(r, 6)}
                {Pick(r, "Milch 1,5 %", "Blumenerde 40 l", "Super E10 32,18 l", "Zahnpasta")}   {Show(Math.Round(gross * 0.6m, 2))} A
                {Pick(r, "Brot", "Schrauben", "Kaugummi", "Seife")}   {Show(gross - Math.Round(gross * 0.6m, 2))} A
                {Pick(r, "SUMME EUR", "Summe €", "Gesamtbetrag", "Zu zahlen")} {Show(gross)}
                Gegeben Bar 100,00
                Rückgeld {Show(100 - gross)}
                MwSt A 19 % {Show(gross - tax)} {Show(tax)} {Show(gross)}
                {printed} {r.Next(8, 21)}:{r.Next(10, 60)} Bon-Nr. {Digits(r, 4)} Kasse {r.Next(1, 9)}
                Vielen Dank für Ihren Einkauf!
                """.Replace("\r", string.Empty);
            return new Paper
            {
                Sender = shop, Kind = "receipt", Noise = noise, Clean = clean, Text = Scan(clean, noise, r), Case = RecipientCase.Receipt, Evidence = Evidence.None, Received = received, DateCase = DateCase.Alone, Date = date,
                Dates = [new DateInLetter(DateRole.Document, date, printed)], TypeName = "Rechnung", FileName = MachineName(received, r), HasTotal = true, Gross = gross, Net = gross - tax, Tax = tax,
            };
        }

        /// <summary>What a hosting company or a marketplace sends.</summary>
        private static Paper EnglishInvoice(int noise, Random r)
        {
            var owner = Company(r);
            var received = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(r.Next(680));
            var date = received.AddDays(-r.Next(0, 31));
            var style = r.Next(5);
            string PrintEnglish(DateTime d) => d.ToString(style switch { 0 => "d MMMM yyyy", 1 => "MMMM d, yyyy", 2 => "MMM d, yyyy", 3 => "yyyy-MM-dd", _ => "dd-MMM-yyyy" }, CultureInfo.InvariantCulture);
            var dates = new List<DateInLetter>();
            string Print(DateRole role, DateTime d) { var p = PrintEnglish(d); dates.Add(new DateInLetter(role, d, p)); return p; }
            var sign = Pick(r, "$", "€", "£");
            var net = Math.Round((decimal)(5 + r.NextDouble() * 900), 2);
            var tax = Math.Round(net * 0.20m, 2, MidpointRounding.AwayFromZero);
            string Sum(decimal v) => sign + v.ToString("#,##0.00", CultureInfo.InvariantCulture);
            var number = Pick(r, "INV-", "", "CH") + Digits(r, 7);
            var sender = Pick(r, "Cloudhorst Hosting Ltd", "Rainwood Marketplace Inc.", "Northstar Software LLC");
            var start = new DateTime(date.Year, date.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var head = r.Next(2) == 0
                ? $"Invoice number: {number}\n{Pick(r, "Invoice date", "Date of issue", "Date")}: {Print(DateRole.Document, date)}\nDue date: {Print(DateRole.Due, date.AddDays(14))}"
                : $"Date due {Print(DateRole.Due, date.AddDays(30))}\nInvoice # {number}\nIssued {Print(DateRole.Document, date)}";
            var clean = $"""
                {sender}
                100 Harbour Street
                {Pick(r, "INVOICE", "Invoice", "Tax invoice")}
                {head}
                Bill to
                {owner.Name}
                {owner.Street}
                {owner.City}
                Description Qty Unit price Amount
                {Pick(r, "Virtual server, 4 vCPU", "Team plan (monthly)", "USB microphone")} 1 {Sum(net)} {Sum(net)}
                Billing period: {Print(DateRole.Period, start)} - {Print(DateRole.Period, start.AddMonths(1).AddDays(-1))}
                Subtotal {Sum(net)}
                VAT (20%) {Sum(tax)}
                {Pick(r, "Total", "Total due", "Amount due", "Invoice total")} {Sum(net + tax)}
                {Pick(r, "Payment terms: 14 days net.", "Paid with Visa ending 4242.", "Thank you for your business.")}
                """.Replace("\r", string.Empty);
            return new Paper
            {
                Sender = sender, Kind = "english", Noise = noise, Clean = clean, Text = Scan(clean, noise, r), AddressBlock = null, Case = RecipientCase.CompanyPlain, RecipientId = owner.Id, Evidence = Evidence.Text, Received = received,
                DateCase = DateCase.AfterDue, Date = date, Dates = dates, TypeName = "Rechnung", FileName = MachineName(received, r), Number = number, TitleMust = [["Invoice", "Rechnung"], [number]], HasTotal = true, Gross = net + tax,
                Net = net, Tax = tax,
            };
        }

        private static Paper EInvoice(int noise, Random r)
        {
            var owner = Company(r);
            var sender = Senders()[r.Next(Senders().Count)];
            var date = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(r.Next(680));
            var number = Digits(r, 6);
            var how = r.Next(3);
            var buyer = how switch { 0 => owner.Name.ToUpperInvariant(), 1 => owner.Name.Replace(" GmbH", "").Replace(" UG (haftungsbeschränkt)", ""), _ => "Zentrale Rechnungsannahme" };
            var clean = $"Rechnung\nRechnungssteller Rechnungsempfänger\n{sender.Name} {buyer}\n{sender.Street} {owner.Street}\n{sender.City} {owner.City}\nRechnungsnummer {number}";
            return new Paper
            {
                Sender = sender.Name, Kind = "einvoice", Noise = 0, Clean = clean, Text = clean, Case = RecipientCase.EInvoiceBuyer, RecipientId = owner.Id, Evidence = Evidence.Text, Received = date, Date = date, TypeName = "Rechnung", Number = number,
                FileName = "invoice", IsNamed = true, TitleMust = [["Rechnung"], [number]],
                Invoice = new InvoiceData(sender.Name, number, date, "Invoice", "EUR")
                {
                    SellerVatId = sender.VatId.Replace(" ", ""), BuyerName = buyer, BuyerAddress = $"{owner.Street}, {owner.City}", BuyerVatId = how == 2 ? owner.VatId.Replace(" ", "") : null, GrossAmount = 119, NetAmount = 100, TaxAmount = 19,
                },
            };
        }

        // ----- small helpers ----------------------------------------------------------------------------

        private static string MachineName(DateTime received, Random r) => r.Next(7) switch
        {
            0 => "Scan_" + Digits(r, 4),
            1 => "IMG_" + Digits(r, 4),
            2 => "doc00" + Digits(r, 3),
            3 => $"Scan {received:yyyy-MM-dd} 10-15",
            4 => $"{received:yyyyMMdd}_101533",
            5 => new Guid(Enumerable.Range(0, 16).Select(_ => (byte)r.Next(256)).ToArray()).ToString(),
            _ => $"document({r.Next(1, 9)})",
        };

        private static readonly string[] ShortMonths = ["Jan.", "Feb.", "Mrz.", "Apr.", "Mai", "Jun.", "Jul.", "Aug.", "Sept.", "Okt.", "Nov.", "Dez."];

        private static string PrintGerman(DateTime date, int style) => style switch
        {
            1 => date.ToString("d.M.yy", CultureInfo.InvariantCulture),
            2 => date.ToString("d. MMMM yyyy", German),
            3 => $"{date.Day}. {ShortMonths[date.Month - 1]} {date.Year}",
            4 => date.ToString("dd. MM. yyyy", CultureInfo.InvariantCulture),
            5 => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            6 when date.Day > 12 => date.ToString("dd'/'MM'/'yyyy", CultureInfo.InvariantCulture),
            _ => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
        };

        private static int? PrintedMonth(string word) => Array.FindIndex(German.DateTimeFormat.MonthNames, m => m == word) is >= 0 and var i ? i + 1 : null;

        private static string Show(decimal value) => value.ToString("#,##0.00", German);

        /// <summary>A German VAT id with a valid check digit (ISO 7064, mod 11, 10).</summary>
        private static string MakeValidVat(Random r)
        {
            var digits = Digits(r, 8);
            var product = 10;
            foreach (var c in digits)
            {
                var sum = (c - '0' + product) % 10;
                product = 2 * (sum == 0 ? 10 : sum) % 11;
            }

            return $"DE{digits}{(11 - product) % 10}";
        }
    }
}
