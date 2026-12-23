# How MatPaper recognises a document

What a document is, for whom, from whom and from when is worked out in the background, once its text has been read, and kept with
the document together with the reason. The pages and the API only show it. Everything recognised is a suggestion until somebody
confirms the document.

## The order

`Services/DocumentAnalysisService.cs` goes through the fields one after the other, each step using what the ones before found:

1. **E-invoice** (XRechnung, ZUGFeRD): seller, buyer, amounts, numbers and dates from its data. A credit note gets the type
   "Gutschrift" and negative amounts. When its file cannot be read right now, analysing it again changes nothing.
2. **Recipient** and the direction: did the recipient get the letter or write it?
3. **Correspondent**: entered marks and the seller of an e-invoice, then [what was learned](#the-inbox-learns), then the name. Of a
   letter the recipient wrote it is the other side. Only the other party of an e-invoice is created when it is not in the list yet,
   and never one of the recipients.
4. **Type**: from the e-invoice, else that of the documents it resembles, else by keyword and wording.
5. **Date, number, due date, amounts** from the e-invoice, else from the text; VAT id and IBAN of the sender for the learning.
6. **Tags and project** of the documents before from that correspondent.
7. **Presets of the recipient**: its tags, its project and its storage location, only where nothing else is.
8. **Title**, only when the file name says nothing ("Scan0001") and nobody gave the document one.

## Whose value it is

Every field has a note (`Document.Recognition`, `Services/Recognition/RecognitionNotes.cs`): a **source** that says who gave the
value, a **kind** that says what it was recognised by, and the piece of the document it was recognised by.

| Source | Kinds | Given by |
|---|---|---|
| `user` | | a person, also one who emptied the field |
| `import` | `rule` | the import rule, the import group, the metadata file |
| `einvoice` | `buyer`, `seller`, `sender` | the data of the e-invoice |
| `marks` | `vat`, `tax`, `iban`, `customer`, `mail`, `address`, `name`, `keyword`, `sender` | something entered for a recipient or a correspondent |
| `text` | `name`, `mail`, `sender`, `label`, `position`, `file`, `keyword` | read from the text or the file name |
| `learned` | `similar`, `habit` | documents a person confirmed |
| `preset` | | the recipient (`r` says which) |
| `ai` | `ai` | MatAi |

- A value of a **person or the import** is never changed, unless somebody asks for it ("Analyze again", overwrite). The same goes
  for a value without a note: it was there before there were notes.
- A value the recognition found **itself** may change until it is confirmed. When what it was found by is gone (a mark now belongs to
  another recipient), it is taken back, and so are the presets of a recipient that was wrong.
- **Unsure** marks a guess worth a second look.
- A tag a person took off does not come back.

## For whom

`Services/Recognition/RecipientReader.cs` asks in this order; the first that answers wins, and what is ambiguous or contradicts
itself stays empty:

1. the buyer of the e-invoice (VAT id, tax number, mail address, customer number, then the name);
2. the mail address the mail went to, the exact one before a whole domain (`@firma-a.de`). A mail somebody forwarded from an own
   address says nothing;
3. marks in the text: VAT id, tax number, customer number, IBAN, mail address;
4. the address field: the company before the person ("Firma A GmbH, Herrn Max Mustermann" is the company's), the part before "c/o"
   before the part behind it, the billing address before the delivery address. A person of the family at the address of the company may
   be meant either way: that stays open;
5. the name anywhere else in the text;
6. what was learned.

An own mark can also stand there because the recipient **wrote** the letter. "Ihre USt-IdNr." is the customer's, "Unsere" and the
imprint are the sender's; an own IBAN next to "Lastschrift" is debited, next to "Bitte überweisen Sie" it is to be paid to; and
somebody else in the address field with the own name in the letterhead settles it. When a scan lost the address field, the own VAT id
in the imprint next to the own name or account says the same.

## From whom

`Services/Recognition/CorrespondentReader.cs` takes the names and marks of the recipient out of the text first: in a letter to it the
own company is never the sender, though it can be for another recipient of the same archive. Then every correspondent gets points for
where its marks stand:

| Found | Letterhead, imprint | Text |
|---|---|---|
| Keyword | 85 | 46, several words or a number 70 |
| Keyword in the file name, the subject or the sender of the mail | 85 | |
| Its mail address, its domain, its telephone number | 66 | 52 |
| Its name as a whole line | 80, imprint 70 | 45 |
| Its name with other words | 46 to 70 | 36 to 42 |
| Its name at the start of a longer company name ("Vodafone West GmbH") | 40 | 10 |

A name in a bank line counts a fifth ("Bankverbindung: Sparkasse Köln" is not from the Sparkasse), an ordinary word as a name
("Telefon", "Bank") only alone in the letterhead or with its legal form. From 35 points on it is a suggestion, below 50 an unsure one,
and it must lead the next by 8; entered marks go before names.

**Keywords** are separated by comma, semicolon, bar or line. A plain one is a word or phrase of its own: "OBI" is not in "Immobilien". One
with the signs of a regular expression (`\d`, `[…]`, `.*`) is one.

## Names and numbers in a scan

Names are compared word by word (`Services/Recognition/NameText.cs`): case, accents, "ü" and "ue", l, I and 1, rn and m make no
difference, the legal form may be missing or misread, and a word may be off by one letter from five letters on, more only when it is
long. A name of less than five letters must be exactly right. VAT ids, tax numbers, IBANs and customer numbers are found however they
are grouped, with O for 0, l for 1, S for 5 and B for 8.

The **address field** comes from its place on the first page (`Document.AddressBlock`), else it is looked for in the text: lines above a
postcode and town, with the return address or "Rechnungsadresse" above them.

How well that works is in [RECOGNITION-measured.md](RECOGNITION-measured.md).

## When it happens

- **A new document**: after its text is read. What a person enters meanwhile stays (`DocumentRecognitionService`).
- **A recipient or correspondent was changed, a document was confirmed**: the documents in the inbox are recognised again from their
  text, whenever no new document waits. No file is read for that.
- **The archive** only when somebody asks for it: only recipients that are sure (e-invoice, marks, address field, or learned by an
  identifier), only the tags they bring along. No file is moved.
- **Read again** reads the file once more; a text that is there stays when the file yields none.
- **Filed past the inbox** by its import rule: goes to the storage location of its recipient when the rule names none.

## The inbox learns

A document the user has taken over from the inbox (reviewed, with a text) is a lesson. A new document is
compared with those lessons; when one correspondent clearly wins, the new document gets it — and, if it is a near twin of
earlier ones, their type as well (`Services/LearnedIndex.cs`, `Services/LearnedSuggestions.cs`).

![The inbox says why it gives a correspondent](images/inbox-learned-en.png)

A document filed **past the inbox** teaches nothing until somebody has confirmed it, and neither does a value that was only guessed and
that nobody confirmed. The owner of a document learns from their own and the common ones only. The newest 5,000 are read:
after a change only the texts that are new, and with 5,000 letters the comparison is set up in some 1.3 seconds, in the background, and
answers in 2 milliseconds.

### How a document is compared

- **Text**: the words of the first 6,000 characters and the pairs of neighbouring words, weighted by rarity (the user's own
  address in every letter counts little, the sender's product names and footer count much), plus four-letter pieces of long
  words so that a misread letter still matches. Numbers, amounts and dates are left out. The likeness is the cosine of the two
  weighted sets, 0 … 1.
- **Identifiers**: IBAN (only with valid check digits), VAT id, tax number, web or mail domain (not of a mail provider),
  customer / contract / member number. An identifier that ever came with one correspondent only is that sender's; one that
  came with several (the user's own IBAN on every direct debit) is nobody's, and neither is a mark entered for a recipient. A single
  document filed by mistake does not take an identifier away when four in five say otherwise.
- **Contradiction**: a VAT id, tax number, domain or IBAN in the letter that is *not* the candidate's — while the candidate's
  earlier letters carry their own of that kind — speaks against it, and so does a customer number known as another
  correspondent's. Two utilities on the same billing software write the same letter, but never with the same VAT id and
  domain. An unknown customer number does not count (a new contract with the same sender, a misread digit).

Per correspondent: score = likeness of its most alike document + 0.3 × own identifiers (up to 2) − 0.3 × contradictions
(up to 2) + 0.1 × further near twins (up to 3). The best one is taken when

- it leads the next by the **margin** (0.1), and
- its likeness reaches **sure** (0.6) without any contradiction, or it shares an identifier and the likeness reaches **key**
  (0.1), or it shares two identifiers (more identifiers than contradictions either way).

The type is that of most of the closest documents, from a likeness of **type** (0.6).

### What else is learned

- **For whom**: a customer number that always went to one recipient (95 % sure); an IBAN, tax number, VAT id or mail address that several
  senders used and that always went to one (90 %); the lines of the address field, when several senders wrote there (80 %); and at
  last the habit of the correspondent, three letters or more and nine in ten of them to one recipient (unsure). It counts when
  the rules found nobody or were not sure, and only recipients that were given or confirmed are learned from.
- **Tags**: what at least two and two thirds of the last twelve documents of that correspondent and type have. Tags a recipient
  brought along are not counted.
- **Project**: when the last three have the same, and only one that shows the document to nobody else.

## What the inbox shows

Every field the recognition filled says why, in one sentence made from the note stored with the document
(`Document.Recognition`, `Services/Recognition/FieldReasons.cs`). Under the correspondent the learning gives:

> As with 3 confirmed documents (same customer number, VAT ID, web address), for example *Telefonrechnung März*

The example opens in a new tab to compare; its title is only shown to somebody who may open it. Another value in the field
hides the sentence, the same one shows it again (`matpaper.js`). Nothing is worked out or changed by opening the page.
German and English (`Resources/SharedResource.de.resx`).

## The learning, measured (December 2026)

On invented letters only (`tests/MatPaper.Tests/Support/SyntheticLetters.cs`) — no customer data. An invented household
with 37 senders in 11 families that share templates: four utilities on the same billing software (one of them the grid
operator of another, same town and street), three phone companies, insurers, doctors with the same fee schedule text, shops,
craftsmen, banks, landlords, authorities, clubs. Two or three kinds of letter per sender (invoice, contract, reminder,
annual statement, price notice …), each with its own layout, different recipients of the household, and the noise of a scan:
born digital (half), good scan with ~1.5 % misread characters (30 %), poor scan with ~5 % misread characters, 8 % of words
lost, lines run together and the letterhead lost in half of them (20 %). 29 senders have earlier letters, 8 are new — a new
letter of those must get nothing, least of all the correspondent of its sibling on the same template.

Five households per archive size, four new letters per sender each (740 per archive size: 580 of known senders, 160 of
new ones). *Hit* / *wrong* / *silent* are of the letters of known senders, *false alarm* of the letters of new senders.
Run it again with `MATPAPER_LEARNED_BENCH=report.md dotnet test --filter LearnedBenchmarkTests.Sweep`;
`The_limits_in_use_keep_their_measured_quality` guards the numbers in every test run.

### Before (sure 0.5, key 0.2, margin 0.1, no contradiction rule)

| Earlier letters per sender | Hit | Wrong | Silent | False alarm | Type right |
|---|---|---|---|---|---|
| 1 | 65.0 % | 0.0 % | 35.0 % | 13.1 % | 96.1 % |
| 2 | 76.4 % | 4.7 % | 19.0 % | 26.3 % | 87.1 % |
| 3 | 80.5 % | 4.7 % | 14.8 % | 34.4 % | 86.4 % |
| 6 | 90.5 % | 1.6 % | 7.9 % | 29.4 % | 91.7 % |
| 1–8 | 82.4 % | 5.7 % | 11.9 % | 41.3 % | 86.9 % |

The synthetic calibration of the first version held for distinct senders, but not for senders on a shared template: four in
ten letters of a new sender got the correspondent of its sibling, and one in twenty of a known sender the wrong one.

### Now (sure 0.6, key 0.1, margin 0.1, type 0.6, contradiction rule)

| Earlier letters per sender | Hit | Wrong | Silent | False alarm | Type right |
|---|---|---|---|---|---|
| 1 | 62.6 % | 0.0 % | 37.4 % | 0.0 % | 100.0 % |
| 2 | 76.6 % | 0.2 % | 23.3 % | 2.5 % | 98.4 % |
| 3 | 80.5 % | 1.0 % | 18.4 % | 3.1 % | 96.9 % |
| 6 | 85.0 % | 0.3 % | 14.7 % | 5.6 % | 97.5 % |
| 1–8 | 79.5 % | 0.5 % | 20.0 % | 3.8 % | 97.7 % |

Of all correspondents the learning gives, 1.9 % are wrong (before: 17.2 %), for three points less hits. The contradiction
rule alone (with the new limits, measured without it: 3.3 % wrong, 27.5 % false alarms) does most of it; the limits add the
rest.

By scan quality (1–8 earlier letters): born digital 95.4 % hit / 0.5 % wrong, good scan 83.0 % / 0.5 %, poor scan
54.5 % / 0.6 % — a poor scan rather gets nothing than a wrong one.

### The limits

A grid of sure 0.3–0.7, key 0.05–0.3, margin 0.05–0.25, ordered by hits less three times the mistakes (a wrong correspondent
costs the user more than an empty field), on 1–8 and on one earlier letter per sender:

| Sure | Key | Margin | Hit | Wrong | False alarm | Hit (1 letter) | Wrong (1) | False alarm (1) |
|---|---|---|---|---|---|---|---|---|
| 0.65 | 0.05 | 0.05 | 79.8 % | 0.5 % | 3.1 % | 62.8 % | 0.0 % | 0.0 % |
| 0.55 | 0.05 | 0.05 | 81.4 % | 1.0 % | 5.0 % | 64.3 % | 0.2 % | 0.0 % |
| 0.7 | 0.05 | 0.1 | 78.4 % | 0.2 % | 2.5 % | 61.7 % | 0.0 % | 0.0 % |
| **0.6** | **0.1** | **0.1** | **79.5 %** | **0.5 %** | **3.8 %** | **62.6 %** | **0.0 %** | **0.0 %** |
| 0.5 | 0.2 | 0.1 (before, with the rule) | 79.5 % | 1.4 % | 6.3 % | 60.3 % | 0.0 % | 0.0 % |

The top is flat: 0.55–0.7 differ by a few tenths of a point. 0.6 / 0.1 / 0.1 sits in the middle of it, with no mistake on
one earlier letter; a key likeness of 0.05 instead of 0.1 gains nothing worth trusting an identifier on almost no text.
The type limit: 0.4 → 97.7 % right (434 types given), 0.6 → 97.7 % (385), 0.8 → 99.6 % (247); it stays at 0.6.

### What is left

- **Letters without any sender identifier on a template another sender uses** (a rent increase of two landlords, an
  appointment reminder of two practices with the same software) are told apart only by the name in the letterhead; when
  the scan lost it, the learning may give the sibling. That is most of the 3.8 % false alarms (landlords: 25 %).
- **Poor scans** are often left empty (45 %).
- The set is synthetic: the families are built to be hard (identical text apart from names and numbers); real letters
  of two companies differ more. A check against real archives — with the user's consent and without the texts leaving
  the instance — would tell more than another synthetic round.
