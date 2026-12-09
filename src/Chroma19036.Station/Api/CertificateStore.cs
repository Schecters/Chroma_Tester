using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chroma19036.Station.Services;

namespace Chroma19036.Station.Api;

/// <summary>
/// certificate self-signed ของ HTTPS API: สร้างครั้งแรก (อายุ 10 ปี) เก็บที่ %ProgramData%\ChromaStation\station.pfx
/// รหัสผ่านไฟล์สุ่มแล้วเก็บแบบ DPAPI ใน settings · Dashboard ตรวจด้วย SHA-256 fingerprint (pin) ไม่ใช่ชื่อเครื่อง
/// </summary>
public static class CertificateStore
{
    static readonly string PfxPath = Path.Combine(StationSettings.Folder, "station.pfx");

    public static X509Certificate2 LoadOrCreate(StationSettings settings, StationLog log)
    {
        var pwd = settings.CertPassword;
        if (File.Exists(PfxPath) && pwd.Length > 0)
        {
            try
            {
                return new X509Certificate2(File.ReadAllBytes(PfxPath), pwd, X509KeyStorageFlags.UserKeySet);
            }
            catch (CryptographicException e)
            {
                log.Error("เปิด certificate เดิมไม่ได้ (" + e.Message + ") → สร้างใหม่ — ต้องลงทะเบียน fingerprint ใน Dashboard ใหม่");
                File.Move(PfxPath, PfxPath + $".bad-{DateTime.Now:yyyyMMddHHmmss}", true);
            }
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN=ChromaStation {Environment.MachineName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in LocalIPv4()) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        pwd = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var pfx = cert.Export(X509ContentType.Pfx, pwd);
        Directory.CreateDirectory(StationSettings.Folder);
        File.WriteAllBytes(PfxPath, pfx);
        settings.CertPassword = pwd;
        settings.Save();
        var loaded = new X509Certificate2(pfx, pwd, X509KeyStorageFlags.UserKeySet);
        log.Info("สร้าง certificate ใหม่ SHA-256 " + Fingerprint(loaded));
        return loaded;
    }

    /// <summary>SHA-256 ของ certificate เป็น hex ตัวใหญ่ ไม่มี ":" (ตรงกับที่ Dashboard เทียบ — CLAUDE.md)</summary>
    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData));

    /// <summary>
    /// IP ของการ์ดแลนที่ใช้ต่อไปหา host นั้นจริง (คอมมีหลายการ์ด เช่น WiFi โรงงาน + LAN ไป Chroma)
    /// UDP Connect แค่ให้ Windows เลือก route — ไม่ส่งข้อมูลออกไป / หาไม่ได้ = IPv4 ใบแรก
    /// </summary>
    public static IPAddress? RouteIPv4(string? serverUrl)
    {
        try
        {
            if (Uri.TryCreate(serverUrl, UriKind.Absolute, out var u))
            {
                var target = IPAddress.TryParse(u.Host, out var ip) ? ip
                    : Dns.GetHostAddresses(u.Host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (target != null)
                {
                    using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    s.Connect(target, 9);
                    if (s.LocalEndPoint is IPEndPoint ep && !IPAddress.Any.Equals(ep.Address)) return ep.Address;
                }
            }
        }
        catch
        {
            // ไม่มี route / DNS ไม่ได้ → ใช้ใบแรก
        }
        return LocalIPv4().FirstOrDefault();
    }

    public static IEnumerable<IPAddress> LocalIPv4() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Distinct();
}
