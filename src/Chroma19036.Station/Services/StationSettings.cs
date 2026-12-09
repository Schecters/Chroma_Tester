using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Chroma19036.Core.Plc;
using Chroma19036.Core.Runtime;

namespace Chroma19036.Station.Services;

/// <summary>
/// ค่าตั้งเก็บที่ %ProgramData%\ChromaStation\settings.json
/// API key / รหัสผ่านไฟล์ certificate เข้ารหัสด้วย DPAPI (LocalMachine) — ห้ามเก็บในโฟลเดอร์โปรเจกต์
/// </summary>
public sealed class StationSettings
{
    /// <summary>ตั้ง CHROMA_STATION_DATA = โฟลเดอร์อื่น (ใช้ตอนทดสอบ ไม่ให้ทับค่าตั้งจริง)</summary>
    public static readonly string Folder = Environment.GetEnvironmentVariable("CHROMA_STATION_DATA") is { Length: > 0 } dir
        ? dir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ChromaStation");
    static readonly string FilePath = Path.Combine(Folder, "settings.json");
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ChromaStation.v1");

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>JSON บรรทัดเดียว (API / SSE / outbox / database)</summary>
    public static readonly JsonSerializerOptions JsonCompact = new(Json) { WriteIndented = false };

    /// <summary>เลข id ที่ Dashboard ให้ตอนลงทะเบียน (ส่งเป็น X-Station-Id) — ว่าง = ยังไม่ลงทะเบียน (ยังไม่ส่งขึ้น server)</summary>
    public string StationId { get; set; } = "";
    public string Name { get; set; } = "Chroma 19036";
    /// <summary>ชื่อ Line ที่เครื่องนี้อยู่ — Dashboard ใช้ค่านี้ (จัดกลุ่ม / ระบุเครื่อง) ตามที่คอมเทสส่งมา</summary>
    public string Line { get; set; } = "";
    /// <summary>ส่ง heartbeat (IP / ชื่อ / Line / สถานะ) ขึ้น server ทุกกี่นาที (1-30)</summary>
    public int HeartbeatMinutes { get; set; } = 5;

    public string ChromaHost { get; set; } = "192.168.1.194";
    public int ChromaPort { get; set; } = 2101;
    /// <summary>ใช้เครื่องจำลองใน process (127.0.0.1:SimulatorPort) แทนเครื่องจริง</summary>
    public bool UseSimulator { get; set; }
    public int SimulatorPort { get; set; } = 2111;
    public TesterOptions Tester { get; set; } = new() { Host = "", Port = 2101 };

    public int HttpsPort { get; set; } = 8443;

    public string ServerUrl { get; set; } = "https://10.204.206.1:5173";
    /// <summary>SHA-256 ของ certificate ฝั่ง server (pin) — ว่าง = ต้องเป็น certificate ที่ Windows เชื่อถือ</summary>
    public string ServerCertSha256 { get; set; } = "";

    /// <summary>API key (DPAPI, base64) — ใช้ทั้งรับ X-Api-Key จาก Dashboard และส่งขึ้น server</summary>
    public string? ApiKeyProtected { get; set; }
    public string? CertPasswordProtected { get; set; }

    /// <summary>memory ที่โหลดล่าสุด (เครื่องไม่มีคำสั่งถาม — จำจากการ recall / save ของโปรแกรมนี้)</summary>
    public int MemoryNo { get; set; }

    public PlcConfig Plc { get; set; } = new();

    [JsonIgnore]
    public string ApiKey
    {
        get => Unprotect(ApiKeyProtected);
        set => ApiKeyProtected = Protect(value);
    }

    [JsonIgnore]
    public string CertPassword
    {
        get => Unprotect(CertPasswordProtected);
        set => CertPasswordProtected = Protect(value);
    }

    static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(enc);
    }

    static string Unprotect(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.LocalMachine));
        }
        catch (CryptographicException)
        {
            return ""; // ย้ายไฟล์มาจากเครื่องอื่น = ต้องตั้งใหม่
        }
    }

    public static StationSettings Load()
    {
        Directory.CreateDirectory(Folder);
        if (!File.Exists(FilePath)) return new StationSettings();
        var s = JsonSerializer.Deserialize<StationSettings>(File.ReadAllText(FilePath), Json) ?? new StationSettings();
        s.Plc ??= new PlcConfig();
        s.Tester ??= new TesterOptions();
        return s;
    }

    readonly object saveGate = new();

    public void Save()
    {
        lock (saveGate)
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
    }
}
