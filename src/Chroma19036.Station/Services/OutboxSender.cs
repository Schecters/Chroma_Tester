using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Chroma19036.Station.Services;

/// <summary>
/// ส่ง event ขึ้น server (Station → Dashboard)
///  - ทุก event ลง SQLite ก่อน แล้วส่งเป็นชุด ≤ 100 ไปที่ POST /api/chroma/ingest
///  - ส่งไม่ได้ = ลองใหม่ 5 / 15 / 60 วิ ไม่ทิ้ง · ลบเฉพาะ id ที่ server ตอบใน accepted
///  - POST /api/chroma/heartbeat ทุก HeartbeatMinutes นาที (ค่าเริ่ม 5, สุ่ม ±20% กันหลายเครื่องยิงพร้อมกัน)
///    + ส่งทันทีตอนเปิดโปรแกรม / IP เปลี่ยน / บันทึกค่าตั้ง (HeartbeatNow) → server อัปเดต IP / ชื่อ / Line ตามคอมเทส
///  - certificate ของ server: ตั้ง fingerprint ไว้ = ต้องตรง (pin) · ไม่ตั้ง = ต้องเป็น certificate ที่ Windows เชื่อถือ
/// </summary>
public sealed class OutboxSender : IAsyncDisposable
{
    static readonly int[] RetrySec = { 5, 15, 60 };
    const int BatchSize = 100;

    readonly StationDb db;
    readonly StationLog log;
    readonly Func<StationSettings> settings;
    readonly Func<object> heartbeatBody;
    readonly SemaphoreSlim signal = new(0);
    readonly CancellationTokenSource cts = new();
    Task? loop;
    HttpClient? http;
    string? httpKey;
    int retryIndex;
    bool lastFailed;
    volatile bool heartbeatNow;
    static readonly Random Jitter = new();

    public OutboxSender(StationDb db, StationLog log, Func<StationSettings> settings, Func<object> heartbeatBody)
    {
        this.db = db;
        this.log = log;
        this.settings = settings;
        this.heartbeatBody = heartbeatBody;
        Pending = db.OutboxCount();
    }

    public int Pending { get; private set; }
    public DateTimeOffset? LastSuccess { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>รอบ heartbeat (นาที, 1-30)</summary>
    public static int HeartbeatMinutesOf(StationSettings s) => Math.Clamp(s.HeartbeatMinutes, 1, 30);

    /// <summary>ติดต่อ server สำเร็จภายใน 2.5 รอบ heartbeat</summary>
    public bool Online => LastSuccess is { } t && DateTimeOffset.Now - t < TimeSpan.FromMinutes(HeartbeatMinutesOf(settings()) * 2.5);

    /// <summary>ส่ง heartbeat ทันที (IP เปลี่ยน / ค่าตั้งเปลี่ยน) ไม่ต้องรอรอบ</summary>
    public void HeartbeatNow()
    {
        heartbeatNow = true;
        signal.Release();
    }

    public event Action? Changed;

    public void Start() => loop = Task.Run(() => RunAsync(cts.Token));

    /// <summary>บันทึก event ลง outbox (คืน id) แล้วปลุกให้ส่ง</summary>
    public string Enqueue(string type, string source, string? employeeId, object data)
    {
        var id = Guid.NewGuid().ToString();
        db.InsertOutbox(id, type, DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"), employeeId, source,
            JsonSerializer.Serialize(data, StationSettings.JsonCompact));
        Pending = db.OutboxCount();
        Changed?.Invoke();
        signal.Release();
        return id;
    }

    /// <summary>ค่าตั้ง server เปลี่ยน → สร้าง HttpClient ใหม่ + ส่งทันที</summary>
    public void Kick()
    {
        retryIndex = 0;
        lastFailed = false;
        heartbeatNow = true; // ชื่อ / Line / port อาจเปลี่ยน → แจ้ง server ทันที
        signal.Release();
    }

    async Task RunAsync(CancellationToken ct)
    {
        var nextHeartbeat = DateTime.UtcNow;
        var nextSend = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var s = settings();
                if (string.IsNullOrWhiteSpace(s.ServerUrl) || string.IsNullOrEmpty(s.ApiKey))
                {
                    if (await WaitAsync(TimeSpan.FromSeconds(5), ct)) nextSend = DateTime.UtcNow;
                    continue;
                }
                if (!IsStationIdValid(s.StationId))
                {
                    OnFailure("Station ID ต้องเป็นตัวเลขที่ได้จาก Dashboard ตอนลงทะเบียนเครื่อง (ตั้งค่า F2 → ทั่วไป)");
                    if (await WaitAsync(TimeSpan.FromSeconds(10), ct)) nextSend = DateTime.UtcNow;
                    continue;
                }
                // ยังไม่มี SHA-256 ของ server → ดึงจาก server เอง (ตรวจลายเซ็นด้วย API key)
                if (NormalizeFingerprint(s.ServerCertSha256).Length == 0 && s.ServerUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase))
                    await TryRefreshServerPinAsync(s, "ยังไม่มี Server cert SHA-256", ct);
                var client = Client(s);

                if (heartbeatNow || DateTime.UtcNow >= nextHeartbeat)
                {
                    heartbeatNow = false;
                    var sec = HeartbeatMinutesOf(s) * 60.0;
                    nextHeartbeat = DateTime.UtcNow.AddSeconds(sec * (0.8 + Jitter.NextDouble() * 0.4));
                    await HeartbeatAsync(client, s, ct);
                }

                if (DateTime.UtcNow >= nextSend)
                {
                    var sent = await SendBatchAsync(client, s, ct);
                    if (sent == null)
                    {
                        nextSend = DateTime.UtcNow.AddSeconds(RetrySec[Math.Min(retryIndex++, RetrySec.Length - 1)]);
                    }
                    else
                    {
                        retryIndex = 0;
                        if (sent == BatchSize) continue; // ยังมีค้าง → ส่งชุดต่อไปเลย
                        nextSend = DateTime.MaxValue;    // ไม่มีค้าง → รอ event ใหม่
                    }
                }

                var until = Min(nextHeartbeat, nextSend);
                var wait = until - DateTime.UtcNow;
                var woke = await WaitAsync(wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait, ct);
                // มี event ใหม่ + รอบก่อนส่งสำเร็จ → ส่งทันที (ถ้ารอบก่อนล้มเหลว รอตามรอบ retry)
                if (woke && !lastFailed) nextSend = DateTime.UtcNow;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.Error("outbox: " + e.Message);
                await Task.Delay(1000, CancellationToken.None);
            }
        }
    }

    static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>true = ถูกปลุก (มี event ใหม่ / ค่าตั้งเปลี่ยน)</summary>
    async Task<bool> WaitAsync(TimeSpan t, CancellationToken ct)
    {
        if (t > TimeSpan.FromSeconds(30)) t = TimeSpan.FromSeconds(30);
        return await signal.WaitAsync(t, ct);
    }

    /// <summary>ส่ง 1 ชุด — คืนจำนวนที่ส่ง (0 = ไม่มีค้าง) / null = ส่งไม่สำเร็จ</summary>
    async Task<int?> SendBatchAsync(HttpClient client, StationSettings s, CancellationToken ct)
    {
        var rows = db.PeekOutbox(BatchSize);
        if (rows.Count == 0)
        {
            lastFailed = false;
            return 0;
        }
        var events = new JsonArray();
        foreach (var r in rows)
        {
            events.Add(new JsonObject
            {
                ["id"] = r.Id,
                ["type"] = r.Type,
                ["at"] = r.At,
                ["employeeId"] = r.EmployeeId,
                ["source"] = r.Source,
                ["data"] = JsonNode.Parse(r.Data),
            });
        }
        var body = new JsonObject { ["events"] = events };
        try
        {
            using var req = Request(HttpMethod.Post, s, "/api/chroma/ingest", body.ToJsonString());
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"server ตอบ {(int)res.StatusCode}");
            var json = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
            var accepted = json.TryGetProperty("accepted", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => x.GetString()).Where(x => x != null).Select(x => x!).ToHashSet()
                : new HashSet<string>();
            var mine = rows.Where(r => accepted.Contains(r.Id)).Select(r => r.Id).ToList();
            db.DeleteOutbox(mine);
            Pending = db.OutboxCount();
            OnSuccess();
            if (mine.Count < rows.Count)
            {
                // บางตัว server ไม่รับ — เก็บไว้ลองใหม่ตามรอบ retry
                db.MarkAttempt(rows.Where(r => !accepted.Contains(r.Id)).Select(r => r.Seq));
                lastFailed = true;
                log.Error($"server ไม่รับ event {rows.Count - mine.Count} รายการ — จะลองส่งใหม่");
                return null;
            }
            lastFailed = false;
            return rows.Count;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            db.MarkAttempt(rows.Select(r => r.Seq));
            OnFailure("ส่ง event ไม่ได้: " + Describe(e));
            lastFailed = true;
            if (IsCertFailure(e)) await TryRefreshServerPinAsync(s, "certificate ของ server ไม่ตรงกับที่จำไว้", ct);
            return null;
        }
    }

    async Task HeartbeatAsync(HttpClient client, StationSettings s, CancellationToken ct)
    {
        try
        {
            using var req = Request(HttpMethod.Post, s, "/api/chroma/heartbeat", JsonSerializer.Serialize(heartbeatBody(), StationSettings.JsonCompact));
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"server ตอบ {(int)res.StatusCode}");
            OnSuccess();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            OnFailure("heartbeat ไม่ได้: " + Describe(e));
            if (IsCertFailure(e)) await TryRefreshServerPinAsync(s, "certificate ของ server ไม่ตรงกับที่จำไว้", ct);
        }
    }

    static string Describe(Exception e)
    {
        if (e is TaskCanceledException) return "server ไม่ตอบ (timeout)";
        if (e.Message.Contains("ตอบ 401"))
            return "server ไม่รับ (401) — ตรวจ Station ID (ตัวเลข) และ API key ให้ตรงกับที่ Dashboard ให้มา";
        if (IsCertFailure(e)) return "certificate ของ server ไม่ตรงกับ Server cert SHA-256 ที่ตั้งไว้ — กำลังดึงค่าใหม่จาก server";
        return e.GetBaseException().Message;
    }

    static bool IsCertFailure(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
            if (x is System.Security.Authentication.AuthenticationException) return true;
        return false;
    }

    /// <summary>Station ID = เลข id ที่ Dashboard ให้ตอนลงทะเบียน (server เช็คเป็นตัวเลข)</summary>
    public static bool IsStationIdValid(string? id) => !string.IsNullOrWhiteSpace(id) && id.Trim().Length <= 9 && id.Trim().All(char.IsAsciiDigit) && long.Parse(id.Trim()) > 0;

    // ======================================================================
    // ดึง SHA-256 ของ certificate server ไปอัปเดตเอง
    //  GET /api/chroma/server-cert/signed?nonce=<สุ่ม> + X-Station-Id (ไม่ส่ง API key — ตอนนี้ยังไม่เชื่อ cert)
    //  server ตอบ { sha256, sig } โดย sig = HMAC-SHA256(API key, "chroma-server-cert|<id>|<nonce>|<sha256>")
    //  เชื่อเมื่อ sig ถูก (server จริงเท่านั้นที่รู้ key) และ sha256 = cert ที่ได้จาก TLS จริง (กันคนกลาง) → บันทึก
    // ======================================================================

    DateTime nextPinRefresh = DateTime.MinValue;

    /// <summary>ดึงค่าใหม่ทันที (ปุ่มในหน้าตั้งค่า) — คืนข้อความผล</summary>
    public async Task<string> RefreshServerPinNowAsync(CancellationToken ct = default)
    {
        nextPinRefresh = DateTime.MinValue;
        return await TryRefreshServerPinAsync(settings(), "สั่งจากหน้าตั้งค่า", ct) ?? "ไม่สำเร็จ — ดูรายละเอียดใน log";
    }

    /// <summary>คืนข้อความเมื่อสำเร็จ / null = ไม่สำเร็จ (บันทึก log แล้ว) · ลองได้ไม่เกินนาทีละครั้ง</summary>
    async Task<string?> TryRefreshServerPinAsync(StationSettings s, string why, CancellationToken ct)
    {
        if (DateTime.UtcNow < nextPinRefresh) return null;
        nextPinRefresh = DateTime.UtcNow.AddMinutes(1);
        if (!IsStationIdValid(s.StationId) || s.ApiKey.Length == 0 || string.IsNullOrWhiteSpace(s.ServerUrl)) return null;

        string? presented = null;
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                // ยังไม่เชื่อ cert — รับไว้ก่อนแล้วเทียบกับค่าที่ server เซ็นมา (request นี้ไม่มีความลับ)
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    presented = cert == null ? null : Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                    return cert != null;
                },
            },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var id = long.Parse(s.StationId.Trim()).ToString(); // "07" → "7" ให้ตรงกับที่ server ใช้เซ็น
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{s.ServerUrl.TrimEnd('/')}/api/chroma/server-cert/signed?nonce={nonce}");
            req.Headers.Add("X-Station-Id", id);
            using var res = await client.SendAsync(req, ct);
            var json = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (!res.IsSuccessStatusCode)
            {
                var msg = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var er) ? er.GetString() : null;
                log.Error($"ดึง Server cert SHA-256 ไม่ได้ ({why}): server ตอบ {(int)res.StatusCode} {msg}");
                return null;
            }
            var sha = NormalizeFingerprint(json.GetProperty("sha256").GetString());
            var sig = (json.GetProperty("sig").GetString() ?? "").ToLowerInvariant();
            var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(s.ApiKey),
                Encoding.UTF8.GetBytes($"chroma-server-cert|{id}|{nonce}|{sha}"))).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sig), Encoding.ASCII.GetBytes(expected)))
            {
                log.Error("ดึง Server cert SHA-256: ลายเซ็นไม่ถูกต้อง (API key ไม่ตรงกับ Dashboard?) — ไม่เปลี่ยนค่า");
                return null;
            }
            if (presented == null || presented != sha)
            {
                log.Error("ดึง Server cert SHA-256: certificate ที่ต่ออยู่ไม่ใช่ของ server (อาจมีตัวกลาง) — ไม่เปลี่ยนค่า");
                return null;
            }
            if (sha == NormalizeFingerprint(s.ServerCertSha256)) return "ค่าเดิมถูกต้องอยู่แล้ว";
            var old = s.ServerCertSha256;
            s.ServerCertSha256 = sha;
            s.Save();
            log.Info($"อัปเดต Server cert SHA-256 จาก server ({why}): {(string.IsNullOrEmpty(old) ? "(ว่าง)" : old[..Math.Min(8, old.Length)] + "…")} → {sha}");
            Changed?.Invoke();
            Kick();
            return "อัปเดตแล้ว: " + sha;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException or KeyNotFoundException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            log.Error($"ดึง Server cert SHA-256 ไม่ได้ ({why}): {Describe(e)}");
            return null;
        }
    }

    void OnSuccess()
    {
        var was = Online;
        LastSuccess = DateTimeOffset.Now;
        if (LastError != null || !was) log.Info("ติดต่อ server ได้");
        LastError = null;
        Changed?.Invoke();
    }

    void OnFailure(string message)
    {
        if (LastError != message) log.Error(message);
        LastError = message;
        Changed?.Invoke();
    }

    static HttpRequestMessage Request(HttpMethod method, StationSettings s, string path, string json)
    {
        var req = new HttpRequestMessage(method, s.ServerUrl.TrimEnd('/') + path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-Station-Id", s.StationId);
        req.Headers.Add("X-Api-Key", s.ApiKey);
        return req;
    }

    HttpClient Client(StationSettings s)
    {
        var key = s.ServerUrl + "|" + s.ServerCertSha256;
        if (http != null && httpKey == key) return http;
        http?.Dispose();
        var pin = NormalizeFingerprint(s.ServerCertSha256);
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (pin.Length == 0) return errors == SslPolicyErrors.None;
                    if (cert == null) return false;
                    var actual = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                    return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(pin));
                },
            },
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        httpKey = key;
        return http;
    }

    /// <summary>"AB:CD:.." / "abcd.." → "ABCD.."</summary>
    public static string NormalizeFingerprint(string? s) =>
        new string((s ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        if (loop != null)
        {
            try { await loop; } catch { }
        }
        http?.Dispose();
    }
}
