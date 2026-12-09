using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Chroma19036.Simulator;

/// <summary>TCP server ปลอม (port ตั้งได้, default 2101) ตอบ SCPI แบบเดียวกับ 19036 ผ่าน LAN</summary>
public sealed class FakeChromaServer : IAsyncDisposable
{
    readonly TcpListener listener;
    readonly CancellationTokenSource cts = new();
    readonly ConcurrentDictionary<TcpClient, byte> clients = new();
    Task? acceptLoop;

    public FakeChromaServer(int port, SimDevice device, IPAddress? bind = null)
    {
        Port = port;
        Device = device;
        listener = new TcpListener(bind ?? IPAddress.Loopback, port);
    }

    public int Port { get; }
    public SimDevice Device { get; }

    /// <summary>true = ไม่ตอบ query ใด ๆ (ทดสอบ timeout)</summary>
    public bool Hang { get; set; }

    /// <summary>หน่วงเวลาต่อ 1 บรรทัดคำสั่ง (เครื่องจริงตอบประมาณ 250 ms ไม่ว่าบรรทัดนั้นมีกี่ query)</summary>
    public int DelayMs { get; set; }

    public int ClientCount => clients.Count;

    public void Start()
    {
        listener.Start();
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient c;
            try
            {
                c = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch
            {
                break;
            }
            clients[c] = 0;
            _ = Task.Run(() => HandleAsync(c));
        }
    }

    async Task HandleAsync(TcpClient c)
    {
        try
        {
            using var _ = c;
            var stream = c.GetStream();
            var buf = new byte[8192];
            var sb = new StringBuilder();
            while (!cts.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buf, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                string all;
                int nl;
                while ((nl = (all = sb.ToString()).IndexOf('\n')) >= 0)
                {
                    var line = all[..nl].TrimEnd('\r');
                    sb.Remove(0, nl + 1);
                    // คำสั่งของเครื่องจำลองเท่านั้น: ตัดการเชื่อมต่อทุกตัว / เลิกตอบ (ทดสอบสายหลุด / timeout)
                    if (line.Trim().Equals("SIM:DROP", StringComparison.OrdinalIgnoreCase))
                    {
                        DropAll();
                        return;
                    }
                    if (line.Trim().StartsWith("SIM:HANG", StringComparison.OrdinalIgnoreCase))
                    {
                        Hang = line.Trim().EndsWith("1") || line.Trim().EndsWith("ON", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (line.Trim().StartsWith("SIM:DELAY", StringComparison.OrdinalIgnoreCase))
                    {
                        DelayMs = int.TryParse(line.Trim()[9..].Trim(), out var d) ? Math.Clamp(d, 0, 2000) : 0;
                        continue;
                    }
                    var replies = new List<string>();
                    foreach (var cmd in SimDevice.SplitCommands(line))
                    {
                        // เครื่องจริงหยุดทั้งบรรทัดที่คำสั่งแรกที่ error (คำสั่งหลังจากนั้นไม่ทำ / ไม่ตอบ)
                        var before = Device.ErrorsRaised;
                        var r = Device.Execute(cmd);
                        if (r != null) replies.Add(r);
                        if (Device.ErrorsRaised != before) break;
                    }
                    if (replies.Count > 0 && !Hang)
                    {
                        if (DelayMs > 0) await Task.Delay(DelayMs, cts.Token); // เครื่องจริงหน่วงต่อบรรทัด ไม่ใช่ต่อ query
                        var bytes = Encoding.ASCII.GetBytes(string.Join(";", replies) + "\n");
                        await stream.WriteAsync(bytes, cts.Token);
                    }
                }
            }
        }
        catch
        {
            // client หลุด
        }
        finally
        {
            clients.TryRemove(c, out _);
        }
    }

    /// <summary>ตัดทุก connection (ทดสอบสายหลุด)</summary>
    public void DropAll()
    {
        foreach (var c in clients.Keys)
        {
            try { c.Client.Shutdown(SocketShutdown.Both); } catch { }
            try { c.Dispose(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { listener.Stop(); } catch { }
        DropAll();
        if (acceptLoop != null) await acceptLoop.ConfigureAwait(false);
    }
}
