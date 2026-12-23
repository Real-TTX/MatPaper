# Recognition, measured

How well the rules tell for whom a letter is and read its date, type, amounts, invoice number and title, how that was measured, and
how to measure it again (`Services/Recognition/*Reader.cs`, `Services/InvoiceAmountReader.cs`,
`tests/MatPaper.Tests/RecognitionBenchmarkTests.cs`).

## The letters

- **An invented household** (`SyntheticLetters.Household`): a private person and two companies get invoices, reminders, bank
  statements, notices, contracts, offers, delivery notes, order confirmations, receipts, cancellations and English invoices from
  37 senders. The generator knows the truth of every letter. Each one carries the traps real letters have: a due date
  above the date, a birth date, the date of an earlier letter, a period, a delivery date, "Rechnung" in the text of a
  cancellation, two VAT rates, "netto" next to the total, amounts in a column of their own.
- **Three qualities**: born digital (no mistakes), good scan (a few letters misread), poor scan (many misread, lines lost).
- **52 letters set by hand** (`HandwrittenLetters`): invoices of tradesmen, shops and hosters, phone, power and water bills, tax
  office, insurance, bank, doctor, pharmacy, purchase orders, English and American invoices.

A field is **hit**, **wrong**, **silent** (the letter says it, the reader does not) or a **guess** (the reader says something the
letter does not). A wrong value costs more than an empty field, so the merit is (hits less three times the wrong ones and
guesses) / all letters.

## Before and now

6,000 letters of seeds the readers were not tuned on and whose mistakes nobody had looked at (201 to 205). "Before" is the reader this one replaced; for the total it was
measured on the same number of letters with other seeds (11 to 15).

### Date

| | Hit | Wrong | Silent | Guess | Merit |
|---|---|---|---|---|---|
| born digital, before | 34.3 % | 28.5 % | 37.2 % | 57.3 % | -0.59 |
| **born digital, now** | **100.0 %** | **0.0 %** | **0.0 %** | **0.0 %** | **0.94** |
| good scan, before | 32.8 % | 29.4 % | 37.7 % | 53.9 % | -0.61 |
| **good scan, now** | **96.4 %** | **0.9 %** | **2.7 %** | **1.0 %** | **0.89** |
| poor scan, before | 24.9 % | 32.7 % | 42.4 % | 38.0 % | -0.76 |
| **poor scan, now** | **71.5 %** | **5.8 %** | **22.6 %** | **1.7 %** | **0.50** |

By what stands around the date, all three qualities together:

| | Hit | Wrong | Silent | Letters |
|---|---|---|---|---|
| with a label ("Rechnungsdatum") | 91.0 % | 0.8 % | 8.2 % | 1415 |
| behind the town ("Köln, 05.03.2026") | 91.4 % | 0.3 % | 8.3 % | 648 |
| below a due date | 89.0 % | 1.7 % | 9.3 % | 535 |
| below a period | 88.4 % | 4.0 % | 7.6 % | 303 |
| below a birth date | 90.7 % | 2.0 % | 7.3 % | 343 |
| next to a delivery date | 88.9 % | 6.8 % | 4.3 % | 651 |
| in the heading | 89.2 % | 0.6 % | 10.2 % | 333 |
| alone on its line | 86.3 % | 0.7 % | 12.9 % | 695 |
| only a delivery date (taken, but marked as unsure) | 90.5 % | 1.4 % | 8.2 % | 147 |
| below the date of an earlier letter | 85.9 % | 8.0 % | 6.1 % | 311 |

### Type

| | Hit | Wrong | Silent | Guess | Merit |
|---|---|---|---|---|---|
| born digital, before | 71.6 % | 18.1 % | 10.4 % | 100.0 % | -0.13 |
| **born digital, now** | **100.0 %** | **0.0 %** | **0.0 %** | **0.0 %** | **0.90** |
| good scan, before | 68.7 % | 18.0 % | 13.3 % | 100.0 % | -0.15 |
| **good scan, now** | **99.9 %** | **0.0 %** | **0.1 %** | **0.0 %** | **0.90** |
| poor scan, before | 64.0 % | 17.4 % | 18.7 % | 94.1 % | -0.17 |
| **poor scan, now** | **93.7 %** | **0.5 %** | **5.8 %** | **0.0 %** | **0.83** |

A letter there is no type for (a cancellation, an information) used to get one every time, mostly "Rechnung". Now it stays empty.
The least certain kind is the contract (91.8 % hit, 0.3 % wrong over all qualities).

### Total

| | Hit | Wrong | Silent | Guess | Merit |
|---|---|---|---|---|---|
| born digital, before | 80.6 % | 10.1 % | 9.4 % | 0.0 % | 0.44 |
| **born digital, now** | **100.0 %** | **0.0 %** | **0.0 %** | **0.0 %** | **0.87** |
| good scan, before | 72.3 % | 10.2 % | 17.5 % | 0.0 % | 0.36 |
| **good scan, now** | **98.5 %** | **0.4 %** | **1.1 %** | **0.0 %** | **0.85** |
| poor scan, before | 41.5 % | 16.3 % | 42.2 % | 0.0 % | -0.07 |
| **poor scan, now** | **76.5 %** | **3.2 %** | **20.3 %** | **0.0 %** | **0.58** |

### Net and tax, invoice number, title

There are no numbers of before for these. A title counts as right when it holds the word of the subject (or the type) and, where the letter
has one, its number.

| | Hit | Wrong | Silent | Guess | Merit |
|---|---|---|---|---|---|
| Net and tax, born digital | 100.0 % | 0.0 % | 0.0 % | 0.0 % | 0.70 |
| Net and tax, good scan | 97.1 % | 0.1 % | 2.7 % | 0.0 % | 0.69 |
| Net and tax, poor scan | 61.8 % | 0.7 % | 37.5 % | 0.2 % | 0.40 |
| Invoice number, born digital | 100.0 % | 0.0 % | 0.0 % | 0.0 % | 0.48 |
| Invoice number, good scan | 93.9 % | 5.2 % | 0.9 % | 0.2 % | 0.36 |
| Invoice number, poor scan | 67.2 % | 15.6 % | 17.3 % | 0.6 % | 0.09 |
| Title, born digital | 99.8 % | 0.2 % | 0.0 % | - | 0.99 |
| Title, good scan | 98.5 % | 1.2 % | 0.3 % | - | 0.95 |
| Title, poor scan | 82.3 % | 8.6 % | 9.1 % | - | 0.57 |

A wrong invoice number is mostly the right one with a digit the scan misread; nothing in the letter could tell.

## The recipient

Another 6,000 letters, of seeds nobody had looked at (301 to 305), to a household of one family and two companies. "Wrong" includes the
right recipient on the wrong side: an invoice the company wrote itself, taken for one it got.

| | Hit | Wrong | Silent | Guess | Merit |
|---|---|---|---|---|---|
| born digital | 99.9 % | 0.1 % | 0.0 % | 0.0 % | 0.80 | 2181 |
| good scan | 98.5 % | 0.5 % | 1.1 % | 1.0 % | 0.75 | 1908 |
| poor scan | 81.1 % | 5.5 % | 13.4 % | 2.5 % | 0.48 | 1911 |
| AddressLost (Text) | 90.2 % | 0.0 % | 9.8 % | - | 0.90 | 276 |
| BodyMention (Text) | 96.5 % | 0.9 % | 2.6 % | - | 0.94 | 230 |
| CareOf (Text) | 89.0 % | 5.7 % | 5.3 % | - | 0.72 | 228 |
| CompanyPlain (Text) | 91.6 % | 1.4 % | 7.0 % | - | 0.87 | 725 |
| CompanyPlusPerson (Text) | 94.4 % | 3.4 % | 2.3 % | - | 0.84 | 567 |
| InvoiceVsDelivery (Text) | 92.1 % | 5.7 % | 2.3 % | - | 0.75 | 265 |
| LetterheadLost (Text) | 87.3 % | 0.5 % | 12.3 % | - | 0.86 | 204 |
| Lookalike (Text) | 93.6 % | 0.0 % | 6.4 % | - | 0.94 | 202 |
| Outgoing (Text) | 93.9 % | 5.6 % | 0.4 % | - | 0.77 | 446 |
| PersonAtOtherCompany (LearnedOnly) | 0.0 % | 0.0 % | - | 7.4 % | -0.22 | 203 |
| PersonSameStreet (Text) | 95.1 % | 0.4 % | 4.5 % | - | 0.94 | 972 |
| SalutationOnly (None) | 0.0 % | 0.0 % | - | 0.0 % | 0.00 | 231 |
| Stranger (None) | 0.0 % | 0.0 % | - | 0.0 % | 0.00 | 192 |

The cases below the three qualities are over all qualities; what a digital letter gets wrong is one in a thousand. `PersonAtOtherCompany` is
somebody of the family at the address of the company: only earlier letters can tell which of the two is meant, so the rules should say
nothing. In every other letter the address field was handed over by its place on the page, as the text recognition does it. Without:

| | Hit | Wrong | Silent | Guess | Merit |
|---|---|---|---|---|---|
| born digital | 99.8 % | 0.1 % | 0.1 % | 0.0 % | 0.80 | 2181 |
| good scan | 98.4 % | 0.5 % | 1.1 % | 1.2 % | 0.75 | 1908 |
| poor scan | 67.6 % | 9.5 % | 22.9 % | 2.9 % | 0.28 | 1911 |

## The letters set by hand

Hit / wrong / guess. The scans are the same letters, each read ten times with other mistakes.

| | Born digital | Good scan | Poor scan |
|---|---|---|---|
| Date | 100.0 / 0.0 / 0.0 % | 95.8 / 1.2 / 0.0 % | 72.0 / 7.0 / 15.0 % |
| Type | 100.0 / 0.0 / 0.0 % | 99.5 / 0.0 / 0.0 % | 91.0 / 0.2 / 1.8 % |
| Title | 100.0 / 0.0 % | 97.8 / 1.3 % | 75.1 / 16.0 % |
| Total | 100.0 / 0.0 % | 97.4 / 0.3 % | 76.8 / 7.4 % |
| Net and tax | 100.0 / 0.0 / 0.0 % | 97.0 / 0.5 / 0.0 % | 67.5 / 1.0 / 3.6 % |
| Invoice number | 100.0 / 0.0 / 0.0 % | 95.8 / 2.5 / 0.0 % | 63.8 / 14.2 / 0.4 % |
| Due date | 100.0 / 0.0 / 0.0 % | 90.0 / 0.0 / 0.0 % | 53.3 / 1.1 / 0.9 % |
| IBAN of the seller | 100.0 / 0.0 / 0.0 % | 90.0 / 0.0 / 0.0 % | 51.8 / 0.0 / 0.0 % |
| VAT id of the seller | 100.0 / 0.0 / 0.0 % | 95.0 / 0.0 / 0.5 % | 71.3 / 0.0 / 0.9 % |

**100 % here means: these letters were used for tuning.** What a letter nobody had seen gives is the next table.

## Letters nobody had tuned on

22 of the 52 were written after the readers were done, in two batches, and read once before anything was changed. All born digital.
Afterwards the misses were repaired, so these letters say nothing about the unknown any more; the numbers are those of the first
reading.

| | First batch (12) | Second batch (10) | Together |
|---|---|---|---|
| Date | 7 of 11, 1 wrong | 10 of 10 | 17 of 21, 1 wrong |
| Type | 6 of 8 | 6 of 7 | 12 of 15, 0 wrong |
| Title | 7 of 9 | 6 of 9 | 13 of 18 |
| Total | 5 of 6 | 5 of 6, 1 wrong | 10 of 12, 1 wrong |
| Net and tax | 3 of 3 | 3 of 3 | 6 of 6 |
| Invoice number | 4 of 4 | 4 of 6 | 8 of 10 |
| Due date | 2 of 3 | 4 of 4, 1 guess | 6 of 7, 1 guess |
| IBAN of the seller | 2 of 2 | 3 of 3 | 5 of 5 |
| VAT id of the seller | 2 of 2 | 1 of 1 | 3 of 3 |

So on real letters expect about eight of ten dates, types and totals and seven of ten titles, not all of them. Most misses are an
empty field. The sample is small: one letter more or less moves a line by five to ten points.

## What is left

- **The generator and the readers come from the same hand.** The tables of the household show that nothing got worse and how much a
  scan costs; they do not show how a real archive does. A check on real archives, with the consent of their owners and without the
  texts leaving the instance, would tell more than another invented round.
- **PDF files drawn column by column.** Their text has the amounts and the words of a table in another order than the paper, or glued
  together ("238,00Endsumme"). None of the invented letters had that, so the tables above do not show it; real invoices of shops do it
  often. Glued ones are taken apart, and net, tax and total are also known by their sum and rate; a total alone, far from its word, is
  only a guess.
- **Poor scans** lose a quarter of the dates and totals. A better text (straightened, higher resolution) gains more there than
  another rule.
- **A date below the date of an earlier letter, or next to a delivery date,** is still wrong in seven to eight of a hundred letters over
  all qualities: when the scan destroys the label of the right one, the other looks just as good.

## Measuring again

```
MATPAPER_RECOGNITION_BENCH=C:/temp/recognition.md dotnet test --filter "FullyQualifiedName~RecognitionBenchmarkTests.Sweep"
```

writes the tables to that file and up to sixty mistakes per field, with what was wanted and what was found, to
`recognition.md.failures.txt` next to it. Without the variable the sweep does nothing. Whoever tunes on its mistakes takes other
seeds for the next table.

`The_readers_keep_their_measured_quality` runs with every test run on 1,350 letters of other seeds. Its limits are what was measured
less some room; whoever makes a reader better may raise them, nobody lowers them without a reason in the commit. The same goes for the
limits of `The_recipient_is_found_when_the_letter_names_one`.
