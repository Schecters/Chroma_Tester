using Chroma19036.Core.Modbus;

namespace Chroma19036.Core.Plc;

/// <summary>
/// loop เดียวที่คุยกับ PLC: ต่อ / ต่อใหม่ (0.5 / 1 / 2 / 5 วิ), handshake ทุก pollMs, heartbeat ทุก 1 วิ, OEE ทุก oeePollMs
/// เปลี่ยน config = Dispose ตัวเดิมแล้วสร้างใหม่
/// </summary>
public sealed class PlcService : IAsyncDisposable
{
    static readonly double[] Backoff = { 0.5, 1, 2, 5 };

    readonly PlcConfig cfg;
    readonly IAutoTester tester;
    readonly DeltaPlc plc;
    readonly CancellationTokenSource cts = new();
    Task? loop;
    int heartbeat;
    int failures;

    public PlcService(PlcConfig cfg, IAutoTester tester)
    {
        this.cfg = cfg;
        this.tester = tester;
        plc = new DeltaPlc(cfg);
        Handshake = new AutoHandshake(cfg, plc, tester);
        Handshake.Changed += () => Changed?.Invoke();
        if (cfg.Oee != null) Oee = new OeeCollector(cfg.Oee, cfg.OeePollMs);
    }

    public PlcConfig Config => cfg;
    public AutoHandshake Handshake { get; }
    public OeeCollector? Oee { get; }
    public bool Connected { get; private set; }
    public int Heartbeat => heartbeat;
    public string? LastError { get; private set; }

    /// <summary>สถานะ / สัญญาณเปลี่ยน (เรียกจาก thread ของ PLC loop)</summary>
    public event Action? Changed;

    public void Start()
    {
        if (!cfg.Enabled) return;
        loop = Task.Run(() => RunAsync(cts.Token));
    }

    async Task RunAsync(CancellationToken ct)
    {
        var nextHeartbeat = DateTime.UtcNow;
        var nextOee = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!plc.Connected)
                {
                    await ConnectAsync(ct);
                    continue;
                }

                await Handshake.TickAsync(ct);
                if (!Connected)
                {
                    // ถือว่าต่อได้เมื่ออ่าน / เขียนรอบแรกสำเร็จ (PLC บางตัวรับ TCP แล้วตัดทิ้ง)
                    Connected = true;
                    failures = 0;
                    LastError = null;
                    tester.Log($"ต่อ PLC {cfg.Ip}:{cfg.Port} แล้ว");
                    Changed?.Invoke();
                }

                var now = DateTime.UtcNow;
                if (now >= nextHeartbeat)
                {
                    nextHeartbeat = now.AddSeconds(1);
                    heartbeat = heartbeat >= 32767 ? 0 : heartbeat + 1;
                    if (cfg.Signals.Heartbeat != null) await plc.WriteValueAsync(cfg.Signals.Heartbeat, heartbeat, ct);
                    Changed?.Invoke();
                }
                if (Oee != null && now >= nextOee)
                {
                    nextOee = now.AddMilliseconds(cfg.OeePollMs);
                    await Oee.SampleAsync(plc, DateTimeOffset.Now, ct);
                }
                if (LastError != null)
                {
                    LastError = null;
                    Changed?.Invoke();
                }
                await Task.Delay(cfg.PollMs, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ModbusConnectionException e)
            {
                OnLost(e.Message);
                try { await DelayBackoffAsync(ct); } catch (OperationCanceledException) { break; }
            }
            catch (ModbusDeviceException e)
            {
                // address ผิด / PLC ไม่รับ — การเชื่อมต่อยังอยู่ แจ้งแล้วลองต่อ (ช้าลง กัน log ท่วม)
                if (LastError != e.Message) tester.Log("PLC: " + e.Message + " — ตรวจ address ใน config", true);
                LastError = e.Message;
                Changed?.Invoke();
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
            }
            catch (Exception e)
            {
                tester.Log("PLC loop: " + e.Message, true);
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    async Task ConnectAsync(CancellationToken ct)
    {
        try
        {
            await plc.ConnectAsync(ct);
            Handshake.OnReconnected();
        }
        catch (ModbusConnectionException e)
        {
            failures++;
            if (failures == 1 || failures % 20 == 0) tester.Log($"ต่อ PLC ไม่ได้ (ครั้งที่ {failures}): {e.Message}", true);
            LastError = e.Message;
            Changed?.Invoke();
            await DelayBackoffAsync(ct);
        }
    }

    /// <summary>ต่อใหม่ 0.5 / 1 / 2 / 5 วิ — รีเซ็ตเมื่อคุยกับ PLC สำเร็จจริง</summary>
    Task DelayBackoffAsync(CancellationToken ct) =>
        Task.Delay(TimeSpan.FromSeconds(Backoff[Math.Clamp(failures - 1, 0, Backoff.Length - 1)]), ct);

    void OnLost(string message)
    {
        plc.Close();
        var was = Connected;
        Connected = false;
        LastError = message;
        failures++;
        if (was) tester.Log("PLC หลุด: " + message, true);
        else if (failures % 20 == 0) tester.Log($"PLC ตัดการเชื่อมต่อทันทีหลังต่อ (ครั้งที่ {failures}): {message}", true);
        Handshake.OnDisconnected();
        Oee?.OnDisconnected();
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        if (loop != null)
        {
            try { await loop; } catch { }
        }
        await plc.DisposeAsync();
        Connected = false;
    }
}
