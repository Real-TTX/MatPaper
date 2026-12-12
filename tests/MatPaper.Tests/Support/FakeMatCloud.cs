using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatPaper.Tests.Support;

/// <summary>
/// The routes of MatCloud that MatPaper uses (contract 1.30.0: sign-in in the browser, account, mail, backups, logout), answered in memory like MatCloud does
/// (camelCase, enums as text, <c>ApiError</c>). A sign-in is confirmed by <see cref="Approve"/>, as an account would on MatCloud's confirm page.
/// </summary>
public sealed class FakeMatCloud : HttpMessageHandler
{
    public const string Token = "fake-device-token";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Name, byte[] Bytes, bool Encrypted, DateTimeOffset At)> _backups = [];
    private string _state = "Pending";
    private int _next = 1;

    public string? App { get; private set; }

    public string? Platform { get; private set; }

    public List<JsonObject> Mails { get; } = [];

    public bool MailAvailable { get; set; } = true;

    public bool DeviceRemoved { get; set; }

    public int BackupCount { get { lock (_lock) { return _backups.Count; } } }

    public void Approve() => _state = "Approved";

    public void Reset()
    {
        lock (_lock)
        {
            _state = "Pending";
            DeviceRemoved = false;
            MailAvailable = true;
            Mails.Clear();
            _backups.Clear();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var method = request.Method.Method;
        if (!path.StartsWith("/api/v1/devices/link", StringComparison.Ordinal)
            && (DeviceRemoved || request.Headers.Authorization?.Parameter != Token))
        {
            return Json(new { message = "Bitte neu anmelden." }, HttpStatusCode.Unauthorized);
        }

        switch (method, path)
        {
            case ("POST", "/api/v1/devices/link"):
                var link = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                App = (string?)link["app"];
                Platform = (string?)link["platform"];
                _state = "Pending";
                return Json(new { code = "WXYZ-1234", verificationUrl = "https://cloud.test/Connect?code=WXYZ-1234", pollToken = "poll", expiresInSeconds = 600, intervalSeconds = 1 });
            case ("POST", "/api/v1/devices/link/poll"):
                return _state == "Approved"
                    ? Json(new { state = "Approved", login = new { token = Token, deviceId = 5, account = Account() } })
                    : Json(new { state = _state });
            case ("POST", "/api/v1/devices/logout"):
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ("GET", "/api/v1/account"):
                return Json(Account());
            case ("GET", "/api/v1/mail"):
                return Json(new { available = MailAvailable, senderAddress = "cloud@cloud.test", maxRecipients = 50, maxMessageBytes = 20971520, dailyLimit = 200, sentToday = Mails.Count, sentMonth = Mails.Count });
            case ("POST", "/api/v1/mail/send"):
                if (!MailAvailable)
                {
                    return Json(new { message = "Diese MatCloud versendet keine Mails." }, HttpStatusCode.ServiceUnavailable);
                }

                var mail = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                lock (_lock)
                {
                    Mails.Add(mail);
                }

                return Json(new { id = Mails.Count, sentAt = DateTimeOffset.UtcNow });
            case ("GET", "/api/v1/backups"):
                lock (_lock)
                {
                    return Json(new
                    {
                        items = _backups.OrderByDescending(b => b.Value.At).Select(b => Info(b.Key)).ToList(),
                        usedBytes = _backups.Values.Sum(b => (long)b.Bytes.Length),
                        quotaBytes = 10L * 1024 * 1024 * 1024,
                        keep = 10,
                    });
                }
        }

        if (path.StartsWith("/api/v1/backups/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(path["/api/v1/backups/".Length..]);
            if (method == "PUT")
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                var encrypted = request.RequestUri.Query.Contains("encrypted=true", StringComparison.Ordinal);
                string key;
                lock (_lock)
                {
                    key = "b" + _next++;
                    _backups[key] = (id, bytes, encrypted, DateTimeOffset.UtcNow.AddSeconds(_next));
                }

                return Json(Info(key), HttpStatusCode.Created);
            }

            lock (_lock)
            {
                if (!_backups.TryGetValue(id, out var backup))
                {
                    return Json(new { message = "Diese Sicherung gibt es nicht." }, HttpStatusCode.NotFound);
                }

                if (method == "DELETE")
                {
                    _backups.Remove(id);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(backup.Bytes) };
            }
        }

        return Json(new { message = "Unbekannt." }, HttpStatusCode.NotFound);
    }

    private object Info(string key)
    {
        var b = _backups[key];
        return new { id = key, name = b.Name, size = b.Bytes.Length, createdAt = b.At, deviceName = "MatPaper (test)", encrypted = b.Encrypted, sha256 = Convert.ToHexStringLower(SHA256.HashData(b.Bytes)), ownDevice = true };
    }

    private static object Account() => new { userName = "firma", displayName = "Muster GmbH", deviceName = "MatPaper (test)", app = "matpaper", serverVersion = "0.1.150" };

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(body, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
}
