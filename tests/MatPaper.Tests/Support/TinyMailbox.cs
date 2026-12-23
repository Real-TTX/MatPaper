using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace MatPaper.Tests.Support;

/// <summary>
/// A mailbox inside the test: just as much IMAP on the loopback address as an import speaks (sign in, search by UID, headers, message, flags, expunge). It
/// keeps the messages and their flags, so a test sees what a run did to them and which ones it fetched.
/// </summary>
public sealed class TinyMailbox : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly SortedDictionary<int, (byte[] Content, string Subject)> _mails = [];

    public TinyMailbox(params MimeMessage[] mails)
    {
        foreach (var mail in mails) { Add(mail); }
        _listener.Start();
        _ = ServeAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IEnumerable<int> Uids => _mails.Keys;

    public Dictionary<int, string> Flags { get; } = [];

    /// <summary>The messages that were downloaded, in order.</summary>
    public List<int> Fetched { get; } = [];

    public void Add(MimeMessage mail)
    {
        using var stream = new MemoryStream();
        mail.WriteTo(new FormatOptions { NewLineFormat = NewLineFormat.Dos }, stream);
        _mails.Add(_mails.Count == 0 ? 1 : _mails.Keys.Last() + 1, (stream.ToArray(), mail.Subject ?? string.Empty));
    }

    public void Dispose() => _listener.Stop();

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await TalkAsync(client.GetStream());
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            // the test is over
        }
    }

    private async Task TalkAsync(NetworkStream stream)
    {
        using var reader = new StreamReader(stream, Encoding.Latin1);
        Task Say(string line) => stream.WriteAsync(Encoding.Latin1.GetBytes(line + "\r\n")).AsTask();

        await Say("* OK [CAPABILITY IMAP4rev1] ready");
        while (await reader.ReadLineAsync() is { } line)
        {
            var parts = line.Split(' ', 3);
            var (tag, command, rest) = (parts[0], parts[1].ToUpperInvariant(), parts.Length > 2 ? parts[2] : string.Empty);
            switch (command)
            {
                case "CAPABILITY":
                    await Say("* CAPABILITY IMAP4rev1");
                    break;
                case "LIST":
                    await Say(rest.Contains("INBOX", StringComparison.OrdinalIgnoreCase) ? "* LIST (\\HasNoChildren) \"/\" INBOX" : "* LIST (\\Noselect) \"/\" \"\"");
                    break;
                case "SELECT":
                    await Say($"* {_mails.Count} EXISTS\r\n* 0 RECENT\r\n* FLAGS (\\Seen \\Deleted \\Flagged)\r\n* OK [PERMANENTFLAGS (\\Seen \\Deleted \\Flagged)] ok\r\n* OK [UIDVALIDITY 1] ok");
                    break;
                case "EXPUNGE":
                    foreach (var uid in _mails.Keys.Where(u => Flags.GetValueOrDefault(u, string.Empty).Contains("Deleted")).ToList())
                    {
                        await Say($"* {Number(uid)} EXPUNGE");
                        _mails.Remove(uid);
                    }

                    break;
                case "LOGOUT":
                    await Say($"* BYE\r\n{tag} OK done");
                    return;
                case "UID":
                    await UidAsync(rest, Say, stream);
                    break;
            }

            await Say($"{tag} OK {(command == "SELECT" ? "[READ-WRITE] " : string.Empty)}done");
        }
    }

    private async Task UidAsync(string rest, Func<string, Task> say, NetworkStream stream)
    {
        var (command, arguments) = (rest.Split(' ')[0].ToUpperInvariant(), rest[(rest.IndexOf(' ') + 1)..]);
        if (command == "SEARCH")
        {
            var sets = Regex.Matches(arguments, @"\bUID ([\d:,*]+)").Select(m => m.Groups[1].Value).ToList();
            await say("* SEARCH " + string.Join(' ', _mails.Keys.Where(u => sets.Count == 0 || sets.Any(s => Holds(s, u)))));
            return;
        }

        var set = arguments.Split(' ')[0];
        foreach (var uid in _mails.Keys.Where(u => Holds(set, u)).ToList())
        {
            var (content, subject) = _mails[uid];
            if (command == "STORE")
            {
                Flags[uid] = Flags.GetValueOrDefault(uid) + arguments[arguments.IndexOf('(')..];
            }
            else if (arguments.Contains("ENVELOPE"))
            {
                await say($"* {Number(uid)} FETCH (UID {uid} ENVELOPE (NIL \"{subject}\" ((NIL NIL \"rechnung\" \"firma-a.example\")) NIL NIL NIL NIL NIL NIL NIL))");
            }
            else
            {
                Fetched.Add(uid);
                await say($"* {Number(uid)} FETCH (UID {uid} BODY[] {{{content.Length}}}");
                await stream.WriteAsync(content);
                await say(")");
            }
        }
    }

    private int Number(int uid) => _mails.Keys.TakeWhile(u => u < uid).Count() + 1;

    private bool Holds(string set, int uid) => set.Split(',').Any(range =>
    {
        var ends = range.Split(':').Select(e => e == "*" || uint.Parse(e) > int.MaxValue ? _mails.Keys.Last() : int.Parse(e)).Order().ToList();
        return uid >= ends[0] && uid <= ends[^1];
    });
}
