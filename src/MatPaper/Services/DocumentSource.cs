namespace MatPaper.Services;

/// <summary>
/// Where an imported file came from, kept on the document as a hint for the recognition: the mail it was attached to, or the folder it lay in.
/// <see cref="To"/> holds every address the mail was delivered to (To, Cc, Delivered-To, the mailbox), comma-separated.
/// </summary>
public sealed record DocumentSource(string? From = null, string? To = null, string? Subject = null, DateTime? DateUtc = null, string? Path = null);
