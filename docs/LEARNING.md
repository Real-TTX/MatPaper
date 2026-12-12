# The inbox learns

A document the user has taken over from the inbox (reviewed, with a correspondent and a text) is a lesson. A new document is
compared with those lessons; when one correspondent clearly wins, the new document gets it — and, if it is a near twin of an
earlier one, that document's type as well. The user's own match rules still come first, the name rules after
(`Services/LearnedIndex.cs`, `Services/LearnedSuggestions.cs`).

![The inbox says why it gives a correspondent](images/inbox-learned-en.png)

## How a document is compared

- **Text**: the words of the first 6,000 characters and the pairs of neighbouring words, weighted by rarity (the user's own
  address in every letter counts little, the sender's product names and footer count much), plus four-letter pieces of long
  words so that a misread letter still matches. Numbers, amounts and dates are left out. The likeness is the cosine of the two
  weighted sets, 0 … 1.
- **Identifiers**: IBAN (only with valid check digits), VAT id, tax number, web or mail domain (not of a mail provider),
  customer / contract / member number. An identifier that ever came with one correspondent only is that sender's; one that
  came with several (the user's own IBAN on every direct debit) is nobody's.
- **Contradiction**: a VAT id, tax number, domain or IBAN in the letter that is *not* the candidate's — while the candidate's
  earlier letters carry their own of that kind — speaks against it, and so does a customer number known as another
  correspondent's. Two utilities on the same billing software write the same letter, but never with the same VAT id and
  domain. An unknown customer number does not count (a new contract with the same sender, a misread digit).

Per correspondent: score = likeness of its most alike document + 0.3 × own identifiers (up to 2) − 0.3 × contradictions
(up to 2) + 0.1 × further near twins (up to 3). The best one is taken when

- it leads the next by the **margin** (0.1), and
- its likeness reaches **sure** (0.6) without any contradiction, or it shares an identifier and the likeness reaches **key**
  (0.1), or it shares two identifiers (more identifiers than contradictions either way).

The type of the most alike document is taken from a likeness of **type** (0.6).

## What the inbox shows

Under the fields of a row whose correspondent the learning gives (whoever set it — the analysis, the inbox or the user):

> Suggested because it is like 3 confirmed documents of **Telefon & Internet**. Most alike: *Telefonrechnung März* (100 %
> similar). Same customer number, VAT ID, web address. The type comes from there as well.

"Documents" are those of that correspondent the new one resembles (at least the key likeness) or shares an identifier with;
the most alike opens in a new tab to compare. When the user picks another correspondent, the line goes (`inbox.js`).
German and English (`Resources/SharedResource.de.resx`).

## Measured (December 2026)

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
