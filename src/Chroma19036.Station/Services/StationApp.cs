using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Chroma19036.Core;
using Chroma19036.Core.Plc;
using Chroma19036.Core.Runtime;
using Chroma19036.Core.Transport;
using Chroma19036.Simulator;
using Chroma19036.Station.Api;

namespace Chroma19036.Station.Services;

/// <summary>ผู้สั่งงาน: WEB (Dashboard, X-User) / PLC / LOCAL (หน้าจอนี้)</summary>
public sealed record Caller(string Source, string? EmployeeId, string? Name)
{
    public static readonly Caller Local = new("LOCAL", null, null);
    public override string ToString() => Source + (EmployeeId != null ? $" {EmployeeId}" : "") + (Name != null ? $" ({Name})" : "");
}

/// <summary>step ของ SAMPLE GET ที่กำลังทำ (ใช้ส่ง event sample_get ตอนจบ)</summary>
public sealed record SampleTag(int Main, int? Sub, string Mode);

public sealed record LastRunInfo(long RunId, string At, string Result, int FailStep, int FailCode, string? FailText, string? Sn,
    string Source, int MemoryNo, string? Reason)
{
    /// <summary>ผลราย step (หน้าจอแสดงตาราง) — ไม่ส่งใน /status</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<StepResult> Steps { get; init; } = Array.Empty<StepResult>();
}

/// <summary>
/// ตัวกลางของ Station: เป็น "เจ้าของเครื่อง" คนเดียว
/// TesterEngine (Chroma) + PlcService (Delta) + OutboxSender (server) + HTTPS API + โหมด Manual / Auto
/// </summary>
public sealed class StationApp : ITesterHost, IAutoTester, IAsyncDisposable
{
    public static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    readonly CancellationTokenSource cts = new();
    readonly Dictionary<long, (int No, string? Name)> runMemory = new();
    readonly SemaphoreSlim plcGate = new(1, 1);
    Task? engineLoop;
    FakeChromaServer? sim;
    ApiServer? api;
    RunCounts today = new(0, 0, 0), shift = new(0, 0, 0);
    DateTime countsAt = DateTime.MinValue;
    string countsShift = "";
    volatile bool memoryNameLoading;
    bool memoryNameLoaded;

    public StationApp(StationSettings settings)
    {
        Settings = settings;
        Log = new StationLog(Path.Combine(StationSettings.Folder, "logs"));
        Db = new StationDb(Path.Combine(StationSettings.Folder, "station.db"));
        Db.Init();
        Hub = new SseHub();
        var (h, p) = Target();
        Engine = new TesterEngine(settings.Tester, this, h, p);
        Engine.StatusChanged += OnEngineStatus;
        Engine.Published += (type, data) => Hub.Publish(type, data);
        Engine.RunningObserved += ctx => Plc?.Handshake.OnRunningObserved(ctx);
        Engine.RunFinished += done => Plc?.Handshake.OnRunFinished(done);
        Engine.OperationFinished += OnOperationFinished;
        Outbox = new OutboxSender(Db, Log, () => Settings, HeartbeatBody);
        Outbox.Changed += () => Changed?.Invoke();
        Certificate = CertificateStore.LoadOrCreate(settings, Log);
        CertSha256 = CertificateStore.Fingerprint(Certificate);
    }

    public StationSettings Settings { get; }
    public StationLog Log { get; }
    public StationDb Db { get; }
    public SseHub Hub { get; }
    public TesterEngine Engine { get; }
    public OutboxSender Outbox { get; }
    public PlcService? Plc { get; private set; }
    public X509Certificate2 Certificate { get; }
    public string CertSha256 { get; }

    /// <summary>Manual | Auto — เปิดโปรแกรมใหม่เริ่มที่ Manual เสมอ</summary>
    public string Mode { get; private set; } = "Manual";
    public string? MemoryName { get; private set; }
    public LastRunInfo? LastRun { get; private set; }
    public string? ApiError { get; private set; }
    public bool ApiRunning => api?.Running == true;

    /// <summary>มีอะไรเปลี่ยน (หน้าจอใช้ refresh) — เรียกจากหลาย thread</summary>
    public event Action? Changed;

    (string Host, int Port) Target() =>
        Settings.UseSimulator ? ("127.0.0.1", Settings.SimulatorPort) : (Settings.ChromaHost, Settings.ChromaPort);

    // ======================================================================
    // เริ่ม / ปิด
    // ======================================================================

    public async Task StartAsync()
    {
        Log.Info($"เปิด Chroma Station {Version} — โหมด Manual");
        if (Settings.UseSimulator) StartSimulator();
        engineLoop = Task.Run(() => Engine.RunAsync(cts.Token));
        await RestartPlcAsync();
        Outbox.Start();
        await RestartApiAsync();
        // DHCP ให้ IP ใหม่ / สลับแลน → แจ้ง server ทันที (Dashboard ต่อมาที่ IP ใหม่เอง)
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    string? lastIp;
    void OnAddressChanged(object? sender, EventArgs e)
    {
        var ip = LocalIp;
        if (ip == lastIp) return;
        Log.Info($"IP ของเครื่องเปลี่ยน {lastIp ?? "-"} → {ip ?? "-"} — แจ้ง server");
        lastIp = ip;
        Outbox.HeartbeatNow();
        Changed?.Invoke();
    }

    /// <summary>IP ล่าสุดที่รู้ (ไม่หาใหม่ทุกครั้ง — ใช้แสดงบนหน้าจอ)</summary>
    public string? CurrentIp => lastIp ??= LocalIp;

    /// <summary>IP ของการ์ดที่ใช้ต่อ server (Dashboard ใช้ต่อกลับมาที่ API ของเครื่องนี้)</summary>
    public string? LocalIp => CertificateStore.RouteIPv4(Settings.ServerUrl)?.ToString();

    void StartSimulator()
    {
        if (sim != null) return;
        try
        {
            sim = new FakeChromaServer(Settings.SimulatorPort, new SimDevice { Scenario = "PassAll", StepSeconds = 2 });
            sim.Start();
            Log.Info($"เปิดเครื่องจำลองที่ 127.0.0.1:{Settings.SimulatorPort}");
        }
        catch (Exception e)
        {
            Log.Error("เปิดเครื่องจำลองไม่ได้: " + e.Message);
            sim = null;
        }
    }

    async Task StopSimulatorAsync()
    {
        if (sim == null) return;
        await sim.DisposeAsync();
        sim = null;
    }

    public FakeChromaServer? Simulator => sim;

    async Task RestartApiAsync()
    {
        if (api != null) await api.DisposeAsync();
        api = new ApiServer(this);
        try
        {
            await api.StartAsync(Settings.HttpsPort, Certificate);
            ApiError = null;
            Log.Info($"เปิด HTTPS API ที่ port {Settings.HttpsPort}");
        }
        catch (Exception e)
        {
            ApiError = e.GetBaseException().Message;
            Log.Error($"เปิด HTTPS port {Settings.HttpsPort} ไม่ได้: {ApiError}");
        }
        Changed?.Invoke();
    }

    async Task RestartPlcAsync()
    {
        await plcGate.WaitAsync();
        try
        {
            if (Plc != null) await Plc.DisposeAsync();
            Plc = null;
            if (!Settings.Plc.Enabled)
            {
                Log.Info("ไม่ได้ตั้ง IP ของ PLC — ไม่ใช้ PLC");
                return;
            }
            var p = new PlcService(Settings.Plc, this);
            p.Changed += OnPlcChanged;
            if (p.Oee != null) p.Oee.MinuteCompleted += OnOeeMinute;
            Plc = p;
            p.Start();
        }
        finally
        {
            plcGate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>ปิดโปรแกรม: SAF:STOP → ปิดทุกอย่าง</summary>
    public async Task ShutdownAsync()
    {
        Log.Info("ปิดโปรแกรม → ส่ง SAF:STOP");
        if (Engine.Connected)
        {
            try { await Engine.RequestStopAsync("ปิดโปรแกรม").WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception e) { Log.Error("ส่ง STOP ตอนปิดไม่ได้: " + e.Message); }
        }
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        cts.Cancel();
        if (engineLoop != null)
        {
            try { await engineLoop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        if (Plc != null) await Plc.DisposeAsync();
        await Outbox.DisposeAsync();
        if (api != null) await api.DisposeAsync();
        await StopSimulatorAsync();
        await Log.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    // ======================================================================
    // ITesterHost
    // ======================================================================

    void ITesterHost.Log(LogDir dir, string text, double? elapsedMs) => Log.Write(dir, text, elapsedMs);

    long ITesterHost.CreateRun(RunContext ctx, string? idn)
    {
        var id = Db.CreateRun(StationDb.Now(), ctx.Source, ctx.Sn, ctx.EmployeeId, Settings.MemoryNo, MemoryName);
        lock (runMemory) runMemory[id] = (Settings.MemoryNo, MemoryName);
        return id;
    }

    void ITesterHost.CompleteRun(RunCompletion done)
    {
        var ctx = done.Run;
        if (ctx.RunId is not { } id) return;
        (int No, string? Name) mem;
        lock (runMemory)
        {
            mem = runMemory.GetValueOrDefault(id, (Settings.MemoryNo, MemoryName));
            runMemory.Remove(id);
        }
        var (failStep, failCode, failText) = RunSummary.FirstFail(done.Steps);
        var result = RunSummary.ResultText(done.Result);
        var steps = done.Steps.Select(s => new
        {
            stepNo = s.Index,
            mode = s.Mode,
            outcome = s.Outcome.ToString(),
            stateCodes = s.StateRaw,
            text = s.Text,
            mets = s.Mets.Select(m => new { label = m.Label, unit = m.Unit, raw = m.Raw }),
            testTime = s.TestTime,
        }).ToList();
        try
        {
            Db.CompleteRun(id, StationDb.Now(), result, failStep, failCode, failText, done.Reason, steps);
        }
        catch (Exception e)
        {
            Log.Error("บันทึกผลลงเครื่องไม่ได้: " + e.Message);
        }
        try
        {
            // Dashboard รู้จัก source แค่ WEB | PLC | LOCAL → เทสที่กด START ที่ตัวเครื่องส่งเป็น LOCAL + startedFrom = DEVICE
            Outbox.Enqueue("test_run", ctx.Source == "DEVICE" ? "LOCAL" : ctx.Source, ctx.EmployeeId, new
            {
                runId = id,
                startedFrom = ctx.Source,
                startedAt = Iso(ctx.StartedAt),
                endedAt = Iso(done.EndedAt),
                sn = ctx.Sn,
                memoryNo = mem.No,
                memoryName = mem.Name,
                result,
                failStep,
                failCode,
                failText,
                reason = done.Reason,
                steps,
            });
        }
        catch (Exception e)
        {
            Log.Error("บันทึก event ผลเทสไม่ได้: " + e.Message);
        }
        LastRun = new LastRunInfo(id, ctx.StartedAt.ToString("yyyy-MM-dd HH:mm:ss"), result, failStep, failCode, failText, ctx.Sn, ctx.Source, mem.No, done.Reason)
        {
            Steps = done.Steps,
        };
        if (done.Result == "Pass") Plc?.Oee?.RecordTesterResult(true);
        else if (done.Result == "Fail") Plc?.Oee?.RecordTesterResult(false);
        countsAt = DateTime.MinValue;
        Changed?.Invoke();
    }

    void ITesterHost.AddSnapshot(string reason, object data)
    {
        try { Db.AddSnapshot(reason, data); }
        catch (Exception e) { Log.Error("เก็บ snapshot ไม่ได้: " + e.Message); }
    }

    void ITesterHost.Fault(Exception e, string where) => Log.Error($"{where}: {e.GetBaseException().Message}");

    static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");

    // ======================================================================
    // IAutoTester (PLC handshake)
    // ======================================================================

    bool IAutoTester.IsAutoMode => Mode == "Auto";
    bool IAutoTester.ChromaConnected => Engine.Connected;
    bool IAutoTester.TesterBusy => Engine.Busy;
    int IAutoTester.MemoryNo => Settings.MemoryNo;
    Task<long> IAutoTester.StartFromPlcAsync() => Engine.StartTestFromPlcAsync(null);
    Task IAutoTester.StopFromPlcAsync(string reason) => Engine.RequestStopAsync(reason);

    void IAutoTester.Log(string text, bool error)
    {
        if (error) Log.Error(text);
        else Log.Info(text);
    }

    // ======================================================================
    // เหตุการณ์
    // ======================================================================

    void OnEngineStatus()
    {
        Hub.Publish("status", Status());
        Changed?.Invoke();
        // ต่อเครื่องได้ครั้งแรก → อ่านชื่อ memory ที่จำไว้
        if (!memoryNameLoaded && !memoryNameLoading && Engine.Connected && !Engine.Busy && Settings.MemoryNo > 0)
        {
            memoryNameLoading = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    var p = (await Engine.ReadProgramsAsync(Settings.MemoryNo, 1)).FirstOrDefault();
                    MemoryName = p?.Name;
                    memoryNameLoaded = true;
                    Changed?.Invoke();
                }
                catch
                {
                    // ลองใหม่ตอนสถานะเปลี่ยนรอบหน้า
                }
                finally
                {
                    memoryNameLoading = false;
                }
            });
        }
    }

    void OnPlcChanged()
    {
        Hub.Publish("plc", PlcStatus());
        Changed?.Invoke();
    }

    void OnOperationFinished(RunContext ctx, IReadOnlyList<Core.Protocol.ScpiError> errs)
    {
        if (ctx.Tag is not SampleTag t) return;
        var ok = errs.Count == 0 && !ctx.StopRequested;
        Log.Info($"SAMPLE GET step {t.Main}{(t.Sub != null ? "." + t.Sub : "")} {(ok ? "สำเร็จ" : "ไม่สำเร็จ")}");
        Outbox.Enqueue("sample_get", ctx.Source, ctx.EmployeeId, new { memoryNo = Settings.MemoryNo, step = t.Main, sub = t.Sub, mode = t.Mode, ok });
    }

    void OnOeeMinute(OeeMinute m)
    {
        Outbox.Enqueue("oee_minute", "PLC", null, new
        {
            minute = Iso(m.Minute),
            runSec = m.RunSec,
            stopSec = m.StopSec,
            alarmSec = m.AlarmSec,
            plannedStopSec = m.PlannedStopSec,
            totalDelta = m.TotalDelta,
            okDelta = m.OkDelta,
            ngDelta = m.NgDelta,
            alarmCodes = m.AlarmCodes,
            testerPass = m.TesterPass,
            testerFail = m.TesterFail,
            idealCtMs = m.IdealCtMs,
        });
    }

    // ======================================================================
    // status
    // ======================================================================

    /// <summary>กะ: เช้า 07:40–19:40 · ดึก 19:40–07:40 (เหมือน MES)</summary>
    public static (string Name, DateTime From, DateTime To) CurrentShift(DateTime now)
    {
        var dayStart = now.Date.AddHours(7).AddMinutes(40);
        var nightStart = now.Date.AddHours(19).AddMinutes(40);
        if (now >= dayStart && now < nightStart) return ("เช้า", dayStart, nightStart);
        if (now >= nightStart) return ("ดึก", nightStart, dayStart.AddDays(1));
        return ("ดึก", nightStart.AddDays(-1), dayStart);
    }

    public (RunCounts Today, RunCounts Shift, string ShiftName) Counts()
    {
        var now = DateTime.Now;
        var sh = CurrentShift(now);
        if ((now - countsAt).TotalSeconds > 30 || countsShift != sh.Name + sh.From.Ticks)
        {
            try
            {
                today = Db.CountRuns(now.Date, now.Date.AddDays(1));
                shift = Db.CountRuns(sh.From, sh.To);
                countsAt = now;
                countsShift = sh.Name + sh.From.Ticks;
            }
            catch (Exception e)
            {
                Log.Error("นับยอดไม่ได้: " + e.Message);
            }
        }
        return (today, shift, sh.Name);
    }

    public bool HandshakeIdle => Plc?.Handshake.IsIdle ?? true;
    public bool Idle => !Engine.Busy && HandshakeIdle;

    public object PlcStatus()
    {
        var p = Plc;
        var hs = p?.Handshake;
        return new
        {
            enabled = Settings.Plc.Enabled,
            connected = p?.Connected ?? false,
            heartbeat = p?.Heartbeat ?? 0,
            start = hs?.Start ?? false,
            stop = hs?.StopBit ?? false,
            busy = hs?.Outputs.Busy ?? false,
            done = hs?.Outputs.Done ?? false,
            error = hs?.Outputs.Error ?? false,
            result = hs?.Outputs.Result ?? 0,
            failStep = hs?.Outputs.FailStep ?? 0,
            failCode = hs?.Outputs.FailCode ?? 0,
            handshake = hs?.State.ToString() ?? "Off",
            lastError = p?.LastError,
            oee = p?.Oee == null ? null : new
            {
                run = p.Oee.LastRun, alarm = p.Oee.LastAlarm, plannedStop = p.Oee.LastPlannedStop, alarmCode = p.Oee.LastAlarmCode,
            },
        };
    }

    public object Status()
    {
        var (t, s, shiftName) = Counts();
        var run = Engine.CurrentRun;
        return new
        {
            stationId = Settings.StationId,
            name = Settings.Name,
            line = Settings.Line,
            ip = CurrentIp,
            port = Settings.HttpsPort,
            version = Version,
            mode = Mode,
            state = Engine.State.ToString(),
            busy = !Idle,
            warning = Engine.Warning,
            connected = new { chroma = Engine.Connected, plc = Plc?.Connected ?? false, server = Outbox.Online },
            idn = Engine.Idn?.Raw,
            memory = new { no = Settings.MemoryNo, name = MemoryName, steps = Engine.StepMain },
            plc = PlcStatus(),
            lastRun = LastRun,
            today = new { total = t.Total, pass = t.Pass, fail = t.Fail },
            shift = new { name = shiftName, total = s.Total, pass = s.Pass, fail = s.Fail },
            outboxPending = Outbox.Pending,
            certSha256 = CertSha256,
            run = run == null ? null : new
            {
                kind = run.Kind, label = run.Label, sn = run.Sn, source = run.Source, runId = run.RunId,
                startedAt = run.StartedAt.ToString("yyyy-MM-dd HH:mm:ss"), stopRequested = run.StopRequested,
            },
            live = Engine.Live,
            operation = Engine.BusyLabel,
            chroma = new { target = $"{Engine.TargetHost}:{Engine.TargetPort}", simulator = Settings.UseSimulator, lastError = Engine.LastError },
            server = new { url = Settings.ServerUrl, lastError = Outbox.LastError },
        };
    }

    object HeartbeatBody() => new
    {
        version = Version,
        ip = lastIp = LocalIp,
        port = Settings.HttpsPort,
        name = Settings.Name,
        line = Settings.Line,
        heartbeatSec = OutboxSender.HeartbeatMinutesOf(Settings) * 60,
        mode = Mode,
        state = Engine.State.ToString(),
        memory = new { no = Settings.MemoryNo, name = MemoryName, steps = Engine.StepMain },
        outboxPending = Outbox.Pending,
    };

    // ======================================================================
    // คำสั่ง (API / หน้าจอ)
    // ======================================================================

    void RequireManual(string what)
    {
        if (Mode != "Manual") throw new StateConflictException($"โหมด Auto — {what}ได้เฉพาะโหมด Manual");
    }

    void RequireIdle()
    {
        if (!Idle) throw new StateConflictException("เครื่องไม่ว่าง (กำลังเทส / ทำงาน / handshake กับ PLC ยังไม่จบ)");
    }

    public string PrepareToken() => Engine.PrepareToken();

    public async Task<object> RecallAsync(int n, Caller who)
    {
        RequireManual("โหลด memory ");
        var r = await Engine.RecallProgramAsync(n);
        if (r.Ok)
        {
            Settings.MemoryNo = n;
            Settings.Save();
            try { MemoryName = (await Engine.ReadProgramsAsync(n, 1)).FirstOrDefault()?.Name; }
            catch { MemoryName = null; }
            memoryNameLoaded = true;
            Log.Info($"โหลด memory {n} ({MemoryName}) โดย {who}");
            Outbox.Enqueue("memory_recall", who.Source, who.EmployeeId, new { memoryNo = n, name = MemoryName });
            Changed?.Invoke();
        }
        return r;
    }

    public async Task<object> SaveAsync(int n, string? name, Caller who)
    {
        RequireManual("บันทึก memory ");
        var r = await Engine.SaveProgramAsync(n, name);
        if (r.Ok)
        {
            Settings.MemoryNo = n;
            Settings.Save();
            MemoryName = r.Saved?.Name ?? name;
            memoryNameLoaded = true;
            Log.Info($"บันทึกลง memory {n} ({MemoryName}) โดย {who}");
            Outbox.Enqueue("memory_save", who.Source, who.EmployeeId, new { memoryNo = n, name = MemoryName });
            Changed?.Invoke();
        }
        return r;
    }

    public async Task<object> WriteStepAsync(int main, int? sub, Dictionary<string, string> values, Caller who)
    {
        RequireManual("แก้ parameter ");
        var r = await Engine.WriteStepAsync(main, sub, values);
        foreach (var w in r.Results.Where(x => x.Ok))
        {
            var before = r.Before.Params.FirstOrDefault(p => p.Path.Equals(w.Path, StringComparison.OrdinalIgnoreCase));
            var after = r.Step.Params.FirstOrDefault(p => p.Path.Equals(w.Path, StringComparison.OrdinalIgnoreCase));
            var oldValue = before?.Display;
            var newValue = after?.Display ?? w.Display;
            Log.Info($"แก้ step {r.Before.Label} {w.Path}: {oldValue} → {newValue} โดย {who}");
            if (oldValue == newValue) continue; // เขียนค่าเดิมซ้ำ — ไม่ใช่การเปลี่ยน
            Outbox.Enqueue("param_change", who.Source, who.EmployeeId, new
            {
                memoryNo = Settings.MemoryNo,
                memoryName = MemoryName,
                step = main,
                sub,
                mode = r.Before.Mode,
                path = before?.Path ?? w.Path,
                label = before?.Label ?? w.Path,
                oldValue,
                newValue,
            });
        }
        return r;
    }

    public async Task<object> DeleteStepAsync(int main, int? sub, Caller who)
    {
        RequireManual("ลบ step ");
        var r = await Engine.DeleteStepAsync(main, sub);
        if (r.Ok)
        {
            Log.Info($"ลบ step {r.Before.Label} ({r.Before.Mode}) โดย {who}");
            Outbox.Enqueue("step_delete", who.Source, who.EmployeeId, new { memoryNo = Settings.MemoryNo, step = main, sub, mode = r.Before.Mode });
        }
        return r;
    }

    public async Task<StepInsertResult> InsertStepAsync(string? mode, int? at, Caller who)
    {
        RequireManual("เพิ่ม / แทรก step ");
        var r = await Engine.InsertStepAsync(mode ?? "", at);
        var created = !r.Message.StartsWith("เครื่องไม่สร้าง"); // สร้าง step ได้ (อาจมีบางช่องคัดลอกไม่ได้)
        if (created)
        {
            Log.Info($"แทรก step {r.At} ({r.Mode}) โดย {who} — {r.Message}");
            Outbox.Enqueue("step_insert", who.Source, who.EmployeeId, new { memoryNo = Settings.MemoryNo, memoryName = MemoryName, at = r.At, mode = r.Mode, total = r.Main });
        }
        else Log.Info($"แทรก step {r.At} ({r.Mode}) ไม่สำเร็จ: {r.Message}");
        return r;
    }

    public async Task<StepModeResult> ChangeStepModeAsync(int main, string? mode, Caller who)
    {
        RequireManual("เปลี่ยนโหมด step ");
        var r = await Engine.ChangeStepModeAsync(main, mode ?? "");
        if (r.Ok)
        {
            Log.Info($"เปลี่ยนโหมด step {main}: {r.From} → {r.To} โดย {who}");
            Outbox.Enqueue("step_mode", who.Source, who.EmployeeId, new { memoryNo = Settings.MemoryNo, memoryName = MemoryName, step = main, from = r.From, to = r.To });
        }
        return r;
    }

    public async Task SampleAsync(int main, int? sub, string? token, Caller who)
    {
        RequireManual("SAMPLE GET ");
        var step = await Engine.ReadStepAsync(main, sub);
        if (step.Mode is not ("IWT" or "ICOMPARE")) throw new UserException("SAMPLE GET ใช้กับ step IWT / IWT COMPARE");
        RequireManual("SAMPLE GET ");
        var prefix = Chroma19036Client.Prefix(main, sub);
        await Engine.StartOperationAsync($"SAMPLE GET step {step.Label} ({step.Mode}) โดย {who}",
            $"{prefix}:{Core.Protocol.Modes.Node(step.Mode)}:CORR:SAMP GET", token, who.Source, who.EmployeeId, new SampleTag(main, sub, step.Mode));
    }

    public Task<long> StartAsync(string? sn, string? token, Caller who)
    {
        RequireManual("สั่ง START ");
        return Engine.StartTestAsync(sn, token, who.Source, who.EmployeeId);
    }

    /// <summary>START จากหน้าจอนี้ (Manual) — ผู้ใช้กดยืนยันใน dialog แล้ว = ออก token แล้วใช้ทันที (ทางเดียวกับ API)</summary>
    public Task<long> StartLocalAsync(string? sn)
    {
        RequireManual("สั่ง START ");
        return Engine.StartTestAsync(sn, Engine.PrepareToken(), "LOCAL", null);
    }

    public Task StopAsync(Caller who) => Engine.RequestStopAsync($"STOP จาก {who}");

    public void SetMode(string mode, Caller who)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "manual" => "Manual",
            "auto" => "Auto",
            _ => throw new UserException("mode ต้องเป็น Manual หรือ Auto"),
        };
        if (m == Mode) return;
        RequireIdle();
        var from = Mode;
        Mode = m;
        Log.Info($"เปลี่ยนโหมด {from} → {m} โดย {who}");
        Outbox.Enqueue("mode_change", who.Source, who.EmployeeId, new { from, to = m });
        Hub.Publish("status", Status());
        Changed?.Invoke();
    }

    public async Task SetPlcConfigAsync(PlcConfig cfg, Caller who)
    {
        RequireManual("แก้ค่าตั้ง PLC ");
        RequireIdle();
        var errs = cfg.Validate();
        if (errs.Count > 0) throw new UserException("ค่าตั้ง PLC ไม่ถูกต้อง: " + string.Join(" · ", errs));
        cfg.Ip = cfg.Ip.Trim();
        Settings.Plc = cfg;
        Settings.Save();
        Log.Info($"ตั้งค่า PLC ใหม่ ({(cfg.Enabled ? cfg.Ip + ":" + cfg.Port : "ไม่ใช้ PLC")}) โดย {who}");
        Outbox.Enqueue("plc_config", who.Source, who.EmployeeId, new { config = cfg });
        await RestartPlcAsync();
    }

    /// <summary>ปุ่ม "ต่อเครื่องใหม่": Chroma + PLC + server (เฉพาะตอนว่าง)</summary>
    public async Task ReconnectAllAsync()
    {
        RequireIdle();
        Log.Info("ต่อเครื่องใหม่ (กดจากหน้าจอ)");
        Engine.Reconnect();
        await RestartPlcAsync();
        Outbox.Kick();
    }

    /// <summary>
    /// ทดสอบต่อ Chroma จากหน้าตั้งค่า — ถ้าเป็นเครื่องที่ต่ออยู่แล้ว ไม่เปิด connection ที่ 2 (เครื่องต่อได้ทีละ 1 อย่างปลอดภัย)
    /// เครื่องอื่น: ต่อ → *IDN? → ปิด (อ่านอย่างเดียว)
    /// </summary>
    public async Task<string> TestChromaAsync(string host, int port)
    {
        if (host.Equals(Engine.TargetHost, StringComparison.OrdinalIgnoreCase) && port == Engine.TargetPort)
            return Engine.Connected
                ? $"เชื่อมต่ออยู่แล้ว ✔\n{Engine.Idn?.Raw}\n{Engine.StepMain} step"
                : $"โปรแกรมกำลังพยายามต่อเครื่องนี้อยู่ (ไม่เปิด connection ซ้อน)\nล่าสุด: {Engine.LastError ?? "-"}";
        var t = new TcpScpiTransport(host, port, 2000, null);
        try
        {
            await t.ConnectAsync(CancellationToken.None);
            var idn = await t.QueryAsync("*IDN?", CancellationToken.None);
            return $"ต่อได้ ✔\n{idn}";
        }
        finally
        {
            t.Close();
        }
    }

    /// <summary>ทดสอบต่อ PLC: ต่อ → อ่าน start (อ่านอย่างเดียว) → ปิด</summary>
    public async Task<string> TestPlcAsync(PlcConfig cfg)
    {
        var errs = cfg.Validate();
        if (errs.Count > 0) return "ค่าตั้งไม่ถูกต้อง:\n" + string.Join("\n", errs);
        if (!cfg.Enabled) return "ยังไม่ได้ใส่ IP ของ PLC";
        await using var p = new DeltaPlc(cfg, 1500);
        await p.ConnectAsync(CancellationToken.None);
        var start = await p.ReadBitAsync(cfg.Signals.Start!, CancellationToken.None);
        var lines = new List<string> { $"ต่อ {cfg.Ip}:{cfg.Port} ได้ ✔", $"start ({cfg.Signals.Start}) = {(start ? 1 : 0)}" };
        if (cfg.Signals.Stop != null) lines.Add($"stop ({cfg.Signals.Stop}) = {(await p.ReadBitAsync(cfg.Signals.Stop, CancellationToken.None) ? 1 : 0)}");
        if (cfg.Signals.Heartbeat != null) lines.Add($"heartbeat ({cfg.Signals.Heartbeat}) = {await p.ReadValueAsync(cfg.Signals.Heartbeat, CancellationToken.None)}");
        return string.Join("\n", lines);
    }

    /// <summary>หน้าตั้งค่าในเครื่อง: เปลี่ยนการเชื่อมต่อ / port / server / key</summary>
    public async Task ApplyLocalSettingsAsync(Action<StationSettings> edit, string? newApiKey, PlcConfig? newPlc)
    {
        var oldTarget = Target();
        var oldSim = Settings.UseSimulator;
        var oldSimPort = Settings.SimulatorPort;
        var oldPort = Settings.HttpsPort;
        if (newPlc != null || oldTarget != TargetOf(edit)) RequireIdle();
        if (newPlc != null)
        {
            RequireManual("แก้ค่าตั้ง PLC ");
            var errs = newPlc.Validate();
            if (errs.Count > 0) throw new UserException("ค่าตั้ง PLC ไม่ถูกต้อง: " + string.Join(" · ", errs));
        }
        edit(Settings);
        if (newApiKey != null) Settings.ApiKey = newApiKey;
        if (newPlc != null)
        {
            newPlc.Ip = newPlc.Ip.Trim();
            Settings.Plc = newPlc;
        }
        Settings.Save();
        Log.Info("บันทึกค่าตั้งจากหน้าจอแล้ว");

        if (oldSim != Settings.UseSimulator || oldSimPort != Settings.SimulatorPort)
        {
            await StopSimulatorAsync();
            if (Settings.UseSimulator) StartSimulator();
        }
        var (h, p) = Target();
        if ((h, p) != oldTarget || oldSim != Settings.UseSimulator) Engine.SetTarget(h, p);
        if (newPlc != null)
        {
            Outbox.Enqueue("plc_config", "LOCAL", null, new { config = newPlc });
            await RestartPlcAsync();
        }
        if (oldPort != Settings.HttpsPort) await RestartApiAsync();
        Outbox.Kick();
        Changed?.Invoke();
    }

    (string, int) TargetOf(Action<StationSettings> edit)
    {
        var copy = new StationSettings
        {
            UseSimulator = Settings.UseSimulator, SimulatorPort = Settings.SimulatorPort,
            ChromaHost = Settings.ChromaHost, ChromaPort = Settings.ChromaPort,
        };
        edit(copy);
        return copy.UseSimulator ? ("127.0.0.1", copy.SimulatorPort) : (copy.ChromaHost, copy.ChromaPort);
    }
}
