using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Chroma19036.Core.Protocol;
using Chroma19036.Core.Transport;

namespace Chroma19036.Core.Runtime;

public enum TesterState { Disconnected, Connecting, Idle, Starting, Running, Collecting, Operation }

public sealed class RunContext
{
    public string Kind { get; init; } = "TEST"; // TEST | OPERATION
    public string Label { get; init; } = "";
    public string? Sn { get; init; }
    /// <summary>ใครสั่ง: WEB | PLC | LOCAL | DEVICE (กด START ที่ตัวเครื่อง / Handler — โปรแกรมเห็นแล้วตามอ่านผล)</summary>
    public string Source { get; init; } = "LOCAL";
    public string? EmployeeId { get; init; }
    public long? RunId { get; set; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public volatile bool StopRequested;
    /// <summary>poll แล้วเห็นเครื่อง RUNNING อย่างน้อยหนึ่งครั้ง</summary>
    public volatile bool RunningObserved;
    public bool ConnectionLost { get; set; }
    public string? AbortReason { get; set; }
    /// <summary>ข้อมูลของโปรแกรมที่เรียกใช้ (เช่น step ของ SAMPLE GET)</summary>
    public object? Tag { get; init; }
}

/// <summary>ผลของรอบเทสที่จบแล้ว (result = Pass | Fail | Aborted | Error)</summary>
public sealed record RunCompletion(RunContext Run, string Result, int? Total, string? Reason, string? Errors, List<StepResult> Steps)
{
    public DateTimeOffset EndedAt { get; } = DateTimeOffset.Now;
}

public sealed class StepWriteResult
{
    public List<ParamWriteResult> Results { get; init; } = new();
    public StepDefinition Step { get; init; } = new();
    public string Warning { get; init; } = "";
    [JsonIgnore] public StepDefinition Before { get; init; } = new();
}

public sealed class StepDeleteResult
{
    public bool Ok { get; init; }
    public IEnumerable<string> Errors { get; init; } = Array.Empty<string>();
    public int Main { get; init; }
    public int Total { get; init; }
    [JsonIgnore] public StepDefinition Before { get; init; } = new();
}

public sealed record RecallResult(bool Ok, IEnumerable<string> Errors, int Main, int Total);

/// <summary>ผลแทรก / เพิ่ม step (POST /steps)</summary>
public sealed class StepInsertResult
{
    public bool Ok { get; set; }
    public int At { get; set; }
    public string Mode { get; set; } = "";
    public int Main { get; set; }
    public int Total { get; set; }
    public string Message { get; set; } = "";
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>ผลเปลี่ยนโหมดการเทสของ step (PUT /steps/{n}/mode)</summary>
public sealed class StepModeResult
{
    public bool Ok { get; init; }
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public string Message { get; init; } = "";
    public IEnumerable<string> Errors { get; init; } = Array.Empty<string>();
    public StepDefinition? Step { get; init; }
}

public sealed record SaveResult(bool Ok, IEnumerable<string> Errors, ProgramInfo? Saved);

/// <summary>สิ่งที่ engine ต้องการจากโปรแกรมที่ใช้ (เว็บเดิม / Station): log, บันทึกผล, snapshot</summary>
public interface ITesterHost
{
    /// <summary>log ทุก TX / RX / เหตุการณ์</summary>
    void Log(LogDir dir, string text, double? elapsedMs);

    /// <summary>เริ่มรอบเทส → คืนเลข run (ผูก log กับรอบเทส)</summary>
    long CreateRun(RunContext ctx, string? idn);

    /// <summary>จบรอบเทส → บันทึกผล (ห้าม throw)</summary>
    void CompleteRun(RunCompletion done);

    void AddSnapshot(string reason, object data);

    void Fault(Exception e, string where);
}

/// <summary>
/// เจ้าของการเชื่อมต่อเครื่องคนเดียว (ใช้ร่วมกันทั้งเว็บเดิมและ Station)
///  - คำสั่งทุกอย่างเข้าคิว ทำทีละคำสั่ง / STOP อยู่คิวพิเศษ แซงทุกคำสั่ง
///  - งานอ่านยาว ๆ ขัดจังหวะได้ (YieldToken) ให้ STOP / START ได้คิวทันที
///  - TCP หลุดระหว่างเทส → ต่อใหม่แล้วส่ง SAF:STOP เป็นคำสั่งแรก
///  - ผู้สั่งปิด / หลุด เทสยังทำต่อจนจบและบันทึกผล
/// </summary>
public sealed class TesterEngine
{
    sealed record WorkItem(string Label, Func<Chroma19036Client, CancellationToken, Task<object?>> Fn, TaskCompletionSource<object?> Tcs, bool Interruptible);

    public const int TokenSeconds = 15;

    static readonly double[] Backoff = { 0.5, 1, 2, 5 };
    static readonly Regex HvCommandRe = new(
        @"(^|[:;\s])(SAF(ETY)?:)?STAR(T)?(\s|;|$|:ONCE)|\*TRG|CORR(ECTION)?:[A-Z:]*\s+GET|SAMP(LE)?(:DATA)?\s+GET",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex BlockedRe = new(@"KLOC|LOCK:REL|LOCK:REQ|AREP", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    readonly TesterOptions opt;
    readonly ITesterHost host;

    readonly Channel<WorkItem> high = Channel.CreateUnbounded<WorkItem>();
    readonly Channel<WorkItem> normal = Channel.CreateUnbounded<WorkItem>();
    readonly SemaphoreSlim signal = new(0);
    readonly ConcurrentDictionary<string, DateTimeOffset> tokens = new();
    readonly object gate = new();

    TcpScpiTransport? transport;
    Chroma19036Client? client;
    CancellationTokenSource? interruptCts;
    volatile bool connected;
    volatile bool stopOnReconnect;
    volatile bool reconnectRequested = true;
    int backoffIndex;
    DateTime nextConnectAt = DateTime.MinValue;
    int connectFailures;
    RunContext? run;

    public TesterEngine(TesterOptions opt, ITesterHost host, string targetHost, int targetPort)
    {
        this.opt = opt;
        this.host = host;
        TargetHost = targetHost;
        TargetPort = targetPort;
    }

    // ======================================================================
    // เหตุการณ์ (เรียกจาก thread ของคิว — ผู้รับต้องไม่ทำงานนาน)
    // ======================================================================

    /// <summary>สถานะเปลี่ยน (ผู้รับสร้าง snapshot ของตัวเองแล้วส่งต่อ)</summary>
    public event Action? StatusChanged;

    /// <summary>live / runStarted / runCompleted / operationDone (ชื่อ + data เดียวกับเว็บเดิม)</summary>
    public event Action<string, object?>? Published;

    public event Action<RunContext>? RunStarted;
    public event Action<RunContext>? RunningObserved;
    public event Action<RunCompletion>? RunFinished;
    public event Action<RunContext, IReadOnlyList<ScpiError>>? OperationFinished;

    // ======================================================================
    // status
    // ======================================================================

    public TesterOptions Options => opt;
    public string TargetHost { get; private set; }
    public int TargetPort { get; private set; }
    public bool Connected => connected;
    public bool Busy => run != null;
    public RunContext? CurrentRun => run;
    public TesterState State { get; private set; } = TesterState.Disconnected;
    public IdnInfo? Idn { get; private set; }
    public string? Func { get; private set; }
    public string? AfterFail { get; private set; }
    public int StepMain { get; private set; }
    public int StepTotal { get; private set; }
    public bool? DeviceRunning { get; private set; }
    public string? LastError { get; private set; }
    public string? Warning { get; private set; }
    /// <summary>งานยาวที่กำลังทำ (อ่าน step ทั้งหมด ฯลฯ)</summary>
    public string? BusyLabel { get; private set; }
    public LiveReading? Live { get; private set; }
    public List<StepDefinition>? StepsCache { get; private set; }

    void PublishStatus()
    {
        try { StatusChanged?.Invoke(); }
        catch (Exception e) { host.Fault(e, "status"); }
    }

    void Publish(string type, object? data)
    {
        try { Published?.Invoke(type, data); }
        catch (Exception e) { host.Fault(e, "publish " + type); }
    }

    void Raise<T>(Action<T>? ev, T arg, string name)
    {
        try { ev?.Invoke(arg); }
        catch (Exception e) { host.Fault(e, name); }
    }

    void SetState(TesterState s)
    {
        State = s;
        PublishStatus();
    }

    public void ClearWarning()
    {
        Warning = null;
        PublishStatus();
    }

    void Info(string text) => host.Log(LogDir.Info, text, null);
    void Error(string text) => host.Log(LogDir.Error, text, null);

    // ======================================================================
    // คิวคำสั่ง
    // ======================================================================

    /// <summary>
    /// priority = คิวพิเศษ (STOP / START) ทำก่อนคำสั่งอื่น
    /// interruptible = งานอ่าน / เขียนยาว ๆ ที่ STOP / START สั่งหยุดได้ (หยุดระหว่างคำสั่ง)
    /// </summary>
    public async Task<T> ExecAsync<T>(string label, Func<Chroma19036Client, CancellationToken, Task<T>> fn, bool priority = false, bool interruptible = false)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new WorkItem(label, async (c, ct) => await fn(c, ct), tcs, interruptible);
        (priority ? high : normal).Writer.TryWrite(item);
        signal.Release();
        return (T)(await tcs.Task)!;
    }

    /// <summary>วนทำงานจนกว่าจะปิดโปรแกรม — ปิดระหว่างเทส → ส่ง SAF:STOP ก่อนจบ</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var lastHeartbeat = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!connected && (reconnectRequested || DateTime.UtcNow >= nextConnectAt))
                {
                    reconnectRequested = false;
                    await TryConnectAsync(ct);
                    continue;
                }
                if (high.Reader.TryRead(out var item) || normal.Reader.TryRead(out item))
                {
                    await RunItemAsync(item, ct);
                    continue;
                }
                if (connected && !Busy && (DateTime.UtcNow - lastHeartbeat).TotalMilliseconds >= opt.HeartbeatMs)
                {
                    lastHeartbeat = DateTime.UtcNow;
                    await HeartbeatAsync(ct);
                    continue;
                }
                var wait = connected ? opt.HeartbeatMs : (int)Math.Clamp((nextConnectAt - DateTime.UtcNow).TotalMilliseconds, 50, 1000);
                await signal.WaitAsync(Math.Min(wait, 1000), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                host.Fault(e, "worker loop");
                await Task.Delay(200, CancellationToken.None);
            }
        }

        // ปิดโปรแกรมระหว่างเทส → สั่ง STOP ก่อนปิด
        if (connected && client != null && (Busy || DeviceRunning == true))
        {
            try
            {
                using var cts = new CancellationTokenSource(1500);
                await client.W("SAF:STOP", cts.Token);
                Info("ปิดโปรแกรมระหว่างเทส → ส่ง SAF:STOP แล้ว");
            }
            catch
            {
                // ไม่มีทางเลือกอื่น
            }
        }
        transport?.Close();
        // งานที่ค้างในคิว → แจ้งว่าไม่ได้ทำ
        while (high.Reader.TryRead(out var left) || normal.Reader.TryRead(out left)) left.Tcs.TrySetException(new NotConnectedException());
    }

    async Task RunItemAsync(WorkItem item, CancellationToken ct)
    {
        if (!connected || client == null)
        {
            item.Tcs.TrySetException(new NotConnectedException());
            return;
        }
        CancellationTokenSource? cts = null;
        if (item.Interruptible)
        {
            cts = new CancellationTokenSource();
            interruptCts = cts;
            client.YieldToken = cts.Token;
            BusyLabel = item.Label;
            PublishStatus();
        }
        try
        {
            var r = await item.Fn(client, ct);
            item.Tcs.TrySetResult(r);
        }
        catch (OperationCanceledException) when (cts?.IsCancellationRequested == true)
        {
            Info($"หยุด \"{item.Label}\" กลางคัน เพราะมีคำสั่ง STOP / START");
            item.Tcs.TrySetException(new UserException($"หยุด \"{item.Label}\" กลางคัน เพราะมีคำสั่ง STOP / START — กดใหม่ได้"));
        }
        catch (Exception e) when (e is ScpiTimeoutException or ScpiConnectionException)
        {
            OnConnectionLost(e.Message);
            item.Tcs.TrySetException(e);
        }
        catch (Exception e)
        {
            item.Tcs.TrySetException(e);
        }
        finally
        {
            if (cts != null)
            {
                interruptCts = null;
                if (client != null) client.YieldToken = default;
                BusyLabel = null;
                cts.Dispose();
                PublishStatus();
            }
        }
    }

    /// <summary>หยุดงานอ่าน / เขียนยาว ๆ ที่กำลังทำ (ระหว่างคำสั่ง) ให้ STOP / START ได้คิวทันที</summary>
    void InterruptLongWork()
    {
        try { interruptCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    void OnConnectionLost(string message)
    {
        connected = false;
        transport?.Close();
        LastError = message;
        nextConnectAt = DateTime.UtcNow.AddSeconds(Backoff[Math.Min(backoffIndex++, Backoff.Length - 1)]);
        var r = run;
        if (r != null)
        {
            r.ConnectionLost = true;
            stopOnReconnect = true;
            Warning = $"การเชื่อมต่อหลุดระหว่าง{(r.Kind == "TEST" ? "เทส" : "ทำงาน")} ({message}) — จะส่ง STOP ทันทีที่ต่อได้ / ถ้าต่อไม่ได้ ให้กด STOP ที่ตัวเครื่อง";
        }
        Error("การเชื่อมต่อหลุด: " + message);
        if (r == null) State = TesterState.Disconnected;
        PublishStatus();
    }

    async Task TryConnectAsync(CancellationToken ct)
    {
        if (!Busy) State = TesterState.Connecting;
        PublishStatus();
        transport?.Close();
        transport = new TcpScpiTransport(TargetHost, TargetPort, opt.CommandTimeoutMs, host.Log);
        var c = new Chroma19036Client(transport);
        try
        {
            await transport.ConnectAsync(ct);
            if (stopOnReconnect)
            {
                await c.W("SAF:STOP", ct);
                stopOnReconnect = false;
                Info("ต่อใหม่แล้ว → ส่ง SAF:STOP เป็นคำสั่งแรก");
            }
            Idn = await c.IdentifyAsync(ct);
            var running = await c.IsRunningAsync(ct);
            if (running && run == null)
            {
                await c.W("SAF:STOP", ct);
                Warning = "ตอนเชื่อมต่อพบเครื่องกำลังเทสอยู่ (แอปไม่ได้สั่ง) → ส่ง SAF:STOP แล้ว";
                Info(Warning);
                running = false;
            }
            DeviceRunning = running;
            Func = Scpi.Unquote(await c.QSafe("FUNC?", ct) ?? "");
            AfterFail = await c.QSafe("SYST:TCON:FAIL:OPER?", ct);
            (var main, var total) = await c.StepCountAsync(ct);
            (StepMain, StepTotal) = (main, total);
            var errs = await c.DrainErrorsAsync(ct);
            if (errs.Count > 0) Info("error ค้างในเครื่อง: " + string.Join("; ", errs));

            client = c;
            connected = true;
            backoffIndex = 0;
            connectFailures = 0;
            LastError = null;
            if (!Busy) State = TesterState.Idle;
            PublishStatus();
        }
        catch (Exception e) when (e is ScpiConnectionException or ScpiTimeoutException or IOException or System.Net.Sockets.SocketException)
        {
            transport.Close();
            connected = false;
            LastError = e.Message;
            connectFailures++;
            if (connectFailures == 1 || connectFailures % 20 == 0) Error($"เชื่อมต่อไม่ได้ (ครั้งที่ {connectFailures}): {e.Message}");
            nextConnectAt = DateTime.UtcNow.AddSeconds(Backoff[Math.Min(backoffIndex++, Backoff.Length - 1)]);
            if (!Busy) State = TesterState.Disconnected;
            PublishStatus();
        }
    }

    async Task HeartbeatAsync(CancellationToken ct)
    {
        try
        {
            var r = await client!.IsRunningAsync(ct);
            var was = DeviceRunning;
            if (r != DeviceRunning)
            {
                DeviceRunning = r;
                PublishStatus();
            }
            // กด START ที่ตัวเครื่อง / Handler → รับเป็นรอบเทสของโปรแกรม: poll ค่าสด + อ่านผลราย step ตอนจบ + บันทึก
            if (r && was != true && !Busy)
            {
                if (opt.TrackDeviceRuns) AdoptDeviceRun();
                else
                {
                    Warning = "เครื่องกำลังเทสอยู่ (เริ่มจากหน้าเครื่อง / Handler) — กด STOP ได้";
                    PublishStatus();
                }
            }
        }
        catch (Exception e) when (e is ScpiTimeoutException or ScpiConnectionException)
        {
            OnConnectionLost(e.Message);
        }
    }

    async Task<bool> WaitConnectedAsync(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!connected && sw.Elapsed < timeout) await Task.Delay(200);
        return connected;
    }

    public void EnsureIdle()
    {
        if (Busy) throw new StateConflictException("กำลังเทส / ทำงานอยู่ — รอให้จบหรือกด STOP ก่อน");
        if (!connected) throw new NotConnectedException();
    }

    // ======================================================================
    // การเชื่อมต่อ
    // ======================================================================

    /// <summary>เปลี่ยนเครื่องที่ต่อ (ตรวจค่าก่อนเรียก) แล้วต่อใหม่</summary>
    public void SetTarget(string targetHost, int targetPort)
    {
        if (Busy) throw new StateConflictException("กำลังเทสอยู่ — เปลี่ยนการเชื่อมต่อไม่ได้");
        TargetHost = targetHost;
        TargetPort = targetPort;
        Reconnect();
    }

    public void Reconnect()
    {
        if (Busy) throw new StateConflictException("กำลังเทสอยู่ — ต่อใหม่ไม่ได้");
        connected = false;
        transport?.Close();
        backoffIndex = 0;
        reconnectRequested = true;
        State = TesterState.Disconnected;
        signal.Release();
        PublishStatus();
    }

    // ======================================================================
    // Start / STOP / ปฏิบัติการที่จ่ายไฟแรงสูง
    // ======================================================================

    /// <summary>token ยืนยันการจ่ายไฟ ใช้ครั้งเดียว อายุ 15 วินาที</summary>
    public string PrepareToken()
    {
        foreach (var kv in tokens)
            if (kv.Value < DateTimeOffset.Now) tokens.TryRemove(kv.Key, out _);
        var t = Guid.NewGuid().ToString("N");
        tokens[t] = DateTimeOffset.Now.AddSeconds(TokenSeconds);
        return t;
    }

    void ConsumeToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || !tokens.TryRemove(token, out var exp) || exp < DateTimeOffset.Now)
            throw new UserException("การยืนยันหมดอายุหรือถูกใช้ไปแล้ว — กดใหม่อีกครั้ง");
    }

    /// <summary>เริ่มเทสจากผู้ใช้ (เว็บ / API) — ต้องมี token ยืนยัน</summary>
    public Task<long> StartTestAsync(string? sn, string? token, string source = "WEB", string? employeeId = null)
    {
        ConsumeToken(token);
        return StartTestCoreAsync(sn, source, employeeId);
    }

    /// <summary>
    /// เริ่มเทสจากสัญญาณ hardware ของ PLC (Handshake โหมด Auto) — ไม่มี token เพราะสั่งจากตัว Handler หน้าเครื่อง
    /// ผ่านคิวด่วน / AbortIfStopped เหมือน START ปกติ
    /// </summary>
    public Task<long> StartTestFromPlcAsync(string? sn) => StartTestCoreAsync(sn, "PLC", null);

    async Task<long> StartTestCoreAsync(string? sn, string source, string? employeeId)
    {
        sn = string.IsNullOrWhiteSpace(sn) ? null : sn.Trim()[..Math.Min(sn.Trim().Length, 100)];
        RunContext ctx;
        lock (gate)
        {
            EnsureIdle();
            ctx = new RunContext { Kind = "TEST", Label = "เทส", Sn = sn, Source = source, EmployeeId = employeeId };
            run = ctx;
        }
        SetState(TesterState.Starting);
        InterruptLongWork(); // งานอ่านยาว ๆ ค้างอยู่ → หยุดให้ START ได้คิวทันที
        try
        {
            ctx.RunId = host.CreateRun(ctx, Idn?.Raw);
            Info($"เริ่มเทส run {ctx.RunId}{(sn != null ? " SN " + sn : "")} ({source}{(employeeId != null ? " " + employeeId : "")})");
            await ExecAsync("start", async (c, ct) =>
            {
                void AbortIfStopped()
                {
                    // กด STOP ระหว่างรอคิว / ระหว่างเตรียม → ห้ามส่ง SAF:STAR เด็ดขาด
                    if (ctx.StopRequested) throw new UserException("ยกเลิกก่อนเครื่องเริ่ม (กด STOP) — ไม่ได้ส่งคำสั่งเริ่ม");
                }
                AbortIfStopped();
                if (await c.IsRunningAsync(ct)) throw new StateConflictException("เครื่องกำลังเทสอยู่แล้ว");
                var old = await c.DrainErrorsAsync(ct);
                if (old.Count > 0) Info("ล้าง error เก่า: " + string.Join("; ", old));
                var f = Scpi.Unquote(await c.QSafe("FUNC?", ct) ?? "GEN");
                if (!f.StartsWith("GEN", StringComparison.OrdinalIgnoreCase))
                    throw new UserException($"Function ของเครื่องเป็น {f} (ต้องเป็น GENeral) — แก้ที่หน้า ตั้งค่า");
                AbortIfStopped();
                var errs = await c.WriteCheckedAsync("SAF:STAR", ct);
                if (errs.Count > 0) throw new UserException("เครื่องไม่รับคำสั่งเริ่ม: " + string.Join("; ", errs));
                return true;
            }, priority: true);
        }
        catch (Exception e)
        {
            FinishRun(ctx, new List<StepResult>(), ctx.StopRequested ? "Aborted" : "Error", null, e.Message, null);
            throw;
        }
        Publish("runStarted", new { ctx.RunId, ctx.Sn, ctx.Kind });
        Raise(RunStarted, ctx, "runStarted");
        _ = Task.Run(() => MonitorAsync(ctx));
        return ctx.RunId!.Value;
    }

    /// <summary>
    /// เครื่องเริ่มเทสเอง (กด START ที่หน้าเครื่อง / สัญญาณ Handler) — โปรแกรมไม่ได้ส่ง SAF:STAR
    /// รับเป็นรอบเทส Source = DEVICE: ใช้ MonitorAsync เดียวกัน (ค่าสด, MaxRunSeconds, STOP, อ่านผลราย step, บันทึก)
    /// </summary>
    void AdoptDeviceRun()
    {
        RunContext ctx;
        lock (gate)
        {
            if (run != null) return;
            ctx = new RunContext { Kind = "TEST", Label = "เทส (เริ่มจากหน้าเครื่อง)", Source = "DEVICE", RunningObserved = true };
            run = ctx;
        }
        try
        {
            ctx.RunId = host.CreateRun(ctx, Idn?.Raw);
        }
        catch (Exception e)
        {
            host.Fault(e, "สร้างรอบเทสจากหน้าเครื่อง");
        }
        Info($"เครื่องเริ่มเทสเอง (กด START ที่หน้าเครื่อง / Handler) → ตามอ่านผล run {ctx.RunId}");
        Publish("runStarted", new { ctx.RunId, ctx.Sn, ctx.Kind, source = ctx.Source });
        Raise(RunStarted, ctx, "runStarted");
        Raise(RunningObserved, ctx, "runningObserved");
        _ = Task.Run(() => MonitorAsync(ctx));
    }

    public async Task<RunContext> StartOperationAsync(string label, string command, string? token, string source = "WEB", string? employeeId = null, object? tag = null)
    {
        ConsumeToken(token);
        RunContext ctx;
        lock (gate)
        {
            EnsureIdle();
            ctx = new RunContext { Kind = "OPERATION", Label = label, Source = source, EmployeeId = employeeId, Tag = tag };
            run = ctx;
        }
        SetState(TesterState.Operation);
        InterruptLongWork();
        Info($"เริ่ม: {label}");
        try
        {
            await ExecAsync("operation", async (c, ct) =>
            {
                if (ctx.StopRequested) throw new UserException("ยกเลิก (กด STOP) — ไม่ได้ส่งคำสั่ง");
                if (await c.IsRunningAsync(ct)) throw new StateConflictException("เครื่องกำลังเทสอยู่");
                await c.DrainErrorsAsync(ct);
                if (ctx.StopRequested) throw new UserException("ยกเลิก (กด STOP) — ไม่ได้ส่งคำสั่ง");
                var errs = await c.WriteCheckedAsync(command, ct);
                if (errs.Count > 0) throw new UserException("เครื่องไม่รับคำสั่ง: " + string.Join("; ", errs));
                return true;
            }, priority: true);
        }
        catch
        {
            lock (gate) run = null;
            SetState(connected ? TesterState.Idle : TesterState.Disconnected);
            throw;
        }
        _ = Task.Run(() => MonitorAsync(ctx));
        return ctx;
    }

    public async Task RequestStopAsync(string reason)
    {
        var r = run;
        if (r != null)
        {
            r.StopRequested = true;
            r.AbortReason ??= reason;
        }
        Info("STOP: " + reason);
        InterruptLongWork(); // ให้ SAF:STOP ได้คิวทันที ไม่ต้องรองานอ่านยาว ๆ
        if (!connected)
        {
            stopOnReconnect = true;
            Warning = "ยังไม่ได้เชื่อมต่อเครื่อง — จะส่ง STOP ทันทีที่ต่อได้ / ถ้าเครื่องจ่ายไฟอยู่ให้กด STOP ที่ตัวเครื่อง";
            PublishStatus();
            throw new NotConnectedException();
        }
        try
        {
            await ExecAsync("stop", async (c, ct) => { await c.W("SAF:STOP", ct); return true; }, priority: true);
        }
        catch (Exception e) when (e is NotConnectedException or ScpiConnectionException or ScpiTimeoutException)
        {
            stopOnReconnect = true;
            throw;
        }
        PublishStatus();
    }

    async Task MonitorAsync(RunContext ctx)
    {
        var sw = Stopwatch.StartNew();
        if (ctx.Kind == "TEST") SetState(TesterState.Running);
        var timeoutStopSent = false;
        var maxSeconds = ctx.Kind == "TEST" ? opt.MaxRunSeconds : Math.Max(opt.MaxRunSeconds, 60);
        try
        {
            while (true)
            {
                await Task.Delay(opt.PollIntervalMs);
                if (!connected)
                {
                    if (!await WaitConnectedAsync(TimeSpan.FromSeconds(30)))
                    {
                        FinishRun(ctx, new List<StepResult>(), "Aborted", null, "ขาดการเชื่อมต่อกับเครื่องเกิน 30 วินาที (ไม่แน่ใจว่าเครื่องหยุดแล้ว — ตรวจที่ตัวเครื่อง)", null);
                        return;
                    }
                }
                try
                {
                    var (lv, running) = await ExecAsync("poll", async (c, ct) =>
                    {
                        LiveReading? l = ctx.Kind == "TEST" ? await c.FetchAsync(ct) : null;
                        var r = await c.IsRunningAsync(ct);
                        return (l, r);
                    });
                    DeviceRunning = running;
                    if (running && !ctx.RunningObserved)
                    {
                        ctx.RunningObserved = true;
                        Raise(RunningObserved, ctx, "runningObserved");
                    }
                    if (lv != null && running)
                    {
                        Live = lv;
                        Publish("live", new { live = lv, elapsed = sw.Elapsed.TotalSeconds });
                    }
                    if (!running) break;
                }
                catch (Exception e) when (e is NotConnectedException or ScpiTimeoutException or ScpiConnectionException)
                {
                    continue;
                }
                if (!timeoutStopSent && sw.Elapsed.TotalSeconds > maxSeconds)
                {
                    timeoutStopSent = true;
                    try { await RequestStopAsync($"เกินเวลาสูงสุด {maxSeconds} วินาที"); }
                    catch { /* ส่งไม่ได้ = ระบบต่อใหม่แล้วส่ง STOP ให้ */ }
                }
            }

            if (ctx.Kind != "TEST")
            {
                var errs = await ExecAsync("operation errors", (c, ct) => c.DrainErrorsAsync(ct));
                FinishOperation(ctx, errs);
                return;
            }

            SetState(TesterState.Collecting);
            var useState = Idn?.SupportsState ?? true;
            var readout = await ExecAsync("results", (c, ct) => c.ReadResultsAsync(useState, ct));
            if (opt.ReadIwtWaveforms && StepMain == StepTotal)
            {
                foreach (var s in readout.Steps.Where(s => s.Mode == "IWT" && s.Outcome != StepOutcome.Incomplete))
                {
                    var idx = s.Index;
                    s.Waveform = await ExecAsync("waveform", (c, ct) => c.ReadIwtWaveformAsync(idx, ct));
                }
            }
            var errors = await ExecAsync("errors", (c, ct) => c.DrainErrorsAsync(ct));

            string result;
            string? reason = null;
            if (ctx.StopRequested)
            {
                result = "Aborted";
                reason = ctx.AbortReason ?? "กด STOP";
            }
            else if (ctx.ConnectionLost)
            {
                result = "Aborted";
                reason = "การเชื่อมต่อหลุดระหว่างเทส (ส่ง STOP หลังต่อใหม่)";
            }
            else if (readout.Total == 1) result = "Pass";
            else if (readout.Total == -1 || readout.Steps.Any(s => s.Outcome == StepOutcome.Fail)) result = "Fail";
            else if (readout.Steps.Any(s => s.Outcome == StepOutcome.Aborted))
            {
                result = "Aborted";
                reason = "เครื่องหยุดกลางทาง (STOP ที่ตัวเครื่อง / Handler)";
            }
            else if (readout.Completed && readout.Steps.Count > 0 && readout.Steps.All(s => s.Outcome is StepOutcome.Pass or StepOutcome.Skip))
                result = "Pass";
            else
            {
                result = "Error";
                reason = readout.Steps.Count == 0 ? "ไม่มีผลจากเครื่อง (ยังไม่มี step หรือเครื่องไม่ได้เริ่ม)" : "ผลไม่ครบ";
            }
            FinishRun(ctx, readout.Steps, result, readout.Total, reason, errors.Count > 0 ? string.Join("; ", errors) : null);
        }
        catch (Exception e)
        {
            host.Fault(e, "monitor");
            FinishRun(ctx, new List<StepResult>(), ctx.StopRequested ? "Aborted" : "Error", null, "อ่านผลไม่สำเร็จ: " + e.Message, null);
        }
    }

    void FinishOperation(RunContext ctx, List<ScpiError> errs)
    {
        Info($"จบ: {ctx.Label}{(errs.Count > 0 ? " / error: " + string.Join("; ", errs) : "")}");
        Publish("operationDone", new { ctx.Label, errors = errs.Select(e => e.ToString()), stopped = ctx.StopRequested });
        lock (gate) run = null;
        Live = null;
        SetState(connected ? TesterState.Idle : TesterState.Disconnected);
        try { OperationFinished?.Invoke(ctx, errs); }
        catch (Exception e) { host.Fault(e, "operationFinished"); }
    }

    void FinishRun(RunContext ctx, List<StepResult> steps, string result, int? total, string? reason, string? errors)
    {
        var done = new RunCompletion(ctx, result, total, reason, errors, steps);
        if (ctx.RunId is { } id)
        {
            Info($"จบเทส run {id}: {result}{(reason != null ? " — " + reason : "")}");
            try
            {
                host.CompleteRun(done);
            }
            catch (Exception e)
            {
                host.Fault(e, "บันทึกผลไม่ได้");
            }
        }
        lock (gate) run = null;
        Live = null;
        State = connected ? TesterState.Idle : TesterState.Disconnected;
        Publish("runCompleted", new { runId = ctx.RunId, result, total, reason, errors, steps, sn = ctx.Sn });
        PublishStatus();
        if (ctx.Kind == "TEST") Raise(RunFinished, done, "runFinished");
        else
        {
            // operation ที่จบแบบผิดปกติ (หลุด / อ่านไม่ได้) — เว็บเดิมได้ runCompleted เหมือนเดิม
            try { OperationFinished?.Invoke(ctx, new List<ScpiError> { new(-1, reason ?? result) }); }
            catch (Exception e) { host.Fault(e, "operationFinished"); }
        }
    }

    // ======================================================================
    // Console
    // ======================================================================

    public async Task<object> ConsoleAsync(string command, string? token)
    {
        command = (command ?? "").Trim();
        if (command.Length == 0) throw new UserException("กรุณาพิมพ์คำสั่ง");
        if (command.Length > TcpScpiTransport.MaxCommandLength) throw new UserException("คำสั่งยาวเกิน 8190 ตัวอักษร");
        if (command.Contains('\n') || command.Contains('\r')) throw new UserException("พิมพ์ได้ทีละบรรทัด");
        if (BlockedRe.IsMatch(command)) throw new UserException("คำสั่งนี้ใช้ได้เฉพาะ RS232 (คู่มือ 7.5.1) — ห้ามส่งผ่าน LAN");

        if (HvCommandRe.IsMatch(command))
        {
            if (string.IsNullOrEmpty(token)) return new { needConfirm = true, token = PrepareToken() };
            await StartOperationAsync("Console: " + command, command, token);
            return new { started = true, message = "ส่งแล้ว — เครื่องอาจจ่ายไฟแรงสูง กด STOP ได้ตลอด" };
        }

        EnsureIdle();
        var isQuery = command.Contains('?');
        return await ExecAsync("console", async (c, ct) =>
        {
            string? response = null;
            if (isQuery) response = await c.Q(command, ct, 5000);
            else await c.W(command, ct);
            var errs = await c.DrainErrorsAsync(ct);
            return (object)new { response, errors = errs.Select(e => e.ToString()) };
        });
    }

    public Task<List<ScpiError>> ReadErrorsAsync()
    {
        if (!connected) throw new NotConnectedException();
        return ExecAsync("errors", (c, ct) => c.DrainErrorsAsync(ct));
    }

    // ======================================================================
    // Steps / programs
    // ======================================================================

    public async Task<object> ReadStepsAsync()
    {
        EnsureIdle();
        var list = await ExecAsync("อ่าน step ทั้งหมดจากเครื่อง", (c, ct) => c.ReadAllStepsAsync(ct), interruptible: true);
        StepsCache = list;
        StepMain = list.Count(s => s.Sub == null);
        StepTotal = list.Count;
        PublishStatus();
        return new { steps = list, main = StepMain, total = StepTotal };
    }

    public Task<StepDefinition> ReadStepAsync(int main, int? sub)
    {
        EnsureIdle();
        return ExecAsync($"อ่าน step {main}{(sub != null ? "." + sub : "")}", (c, ct) => c.ReadStepAsync(main, sub, ct), interruptible: true);
    }

    /// <summary>กราฟ IWT: Sample waveform + waveform ของการเทสครั้งล่าสุด</summary>
    public async Task<object> ReadStepWavesAsync(int main, int? sub)
    {
        EnsureIdle();
        var label = $"{main}{(sub != null ? "." + sub : "")}";
        var (mode, sample, last) = await ExecAsync($"อ่าน waveform step {label}", async (c, ct) =>
        {
            var m = Modes.Normalize(await c.Q(Chroma19036Client.Prefix(main, sub) + ":MODE?", ct));
            if (m is not ("IWT" or "ICOMPARE")) throw new UserException($"step {label} เป็น {m} — กราฟ waveform ใช้กับ IWT / IWT COMPARE");
            var (s, l) = await c.ReadImpulseWavesAsync(main, sub, m, ct);
            return (m, s, l);
        }, interruptible: true);
        return new { main, sub, mode, sample, last };
    }

    public async Task<StepWriteResult> WriteStepAsync(int main, int? sub, Dictionary<string, string> values)
    {
        EnsureIdle();
        if (values.Count == 0) throw new UserException("ไม่มีค่าที่เปลี่ยน");
        return await ExecAsync($"เขียน step {main}{(sub != null ? "." + sub : "")}", async (c, ct) =>
        {
            var before = await c.ReadStepAsync(main, sub, ct);
            host.AddSnapshot($"ก่อนแก้ step {before.Label} ({before.Mode})", before);
            var defs = StepParamMap.For(before.Mode);
            var prefix = Chroma19036Client.Prefix(main, sub);
            var node = Modes.Node(before.Mode);
            var results = await c.WriteParamsAsync(defs, p => $"{prefix}:{node}:{p.Path}", values, ct);
            var after = await c.ReadStepAsync(main, sub, ct);
            var warn = Modes.Normalize(before.Mode) is "IWT" or "ICOMPARE" &&
                       values.Keys.Any(k => k.Equals("LEV", StringComparison.OrdinalIgnoreCase) || k.Equals("WIDT", StringComparison.OrdinalIgnoreCase))
                ? "เปลี่ยน Voltage / Width ของ IWT แล้ว — ต้องทำ SAMPLE GET ใหม่ก่อนเทส"
                : "แก้พารามิเตอร์แล้วค่า OFFSET / SAMPLE ของ step นี้อาจถูกล้าง — ตรวจ / ทำ CORRECT ใหม่ถ้าจำเป็น";
            return new StepWriteResult { Results = results, Step = after, Warning = warn, Before = before };
        }, interruptible: true);
    }

    public async Task<StepDeleteResult> DeleteStepAsync(int main, int? sub)
    {
        EnsureIdle();
        return await ExecAsync("delete step", async (c, ct) =>
        {
            var before = await c.ReadStepAsync(main, sub, ct);
            host.AddSnapshot($"ก่อนลบ step {before.Label} ({before.Mode})", before);
            var errs = await c.WriteCheckedAsync(Chroma19036Client.Prefix(main, sub) + ":DEL", ct);
            var (m, t) = await c.StepCountAsync(ct);
            (StepMain, StepTotal) = (m, t);
            PublishStatus();
            return new StepDeleteResult { Ok = errs.Count == 0, Errors = errs.Select(e => e.ToString()).ToList(), Main = m, Total = t, Before = before };
        });
    }

    /// <summary>ทดลองเพิ่ม step: ตั้งค่าช่องแรกของโหมดที่ STEP (จำนวน+1) แล้วดูว่าจำนวน step เพิ่มไหม</summary>
    public async Task<object> AddStepAsync(string mode)
    {
        EnsureIdle();
        mode = Modes.Normalize(mode);
        if (!Modes.All.Contains(mode)) throw new UserException("ไม่รู้จักโหมด " + mode);
        return await ExecAsync("add step", async (c, ct) =>
        {
            var (main, total) = await c.StepCountAsync(ct);
            if (main >= 60) throw new UserException("มี step ครบ 60 แล้ว");
            var (path, value) = StepParamMap.CreateProbe(mode);
            var cmd = $"SAF:STEP{main + 1}:{Modes.Node(mode)}:{path} {value}";
            var errs = await c.WriteCheckedAsync(cmd, ct);
            var (main2, total2) = await c.StepCountAsync(ct);
            StepMain = main2;
            StepTotal = total2;
            PublishStatus();
            var ok = main2 > main;
            return (object)new
            {
                ok,
                sent = cmd,
                errors = errs.Select(e => e.ToString()),
                message = ok ? $"เพิ่ม STEP {main2} ({mode}) แล้ว — ตั้งค่าต่อได้เลย" : "เครื่องไม่สร้าง step ใหม่จากคำสั่งนี้ — ให้เพิ่มที่หน้าเครื่อง (PROGRAM > NEW STEP)",
            };
        });
    }

    /// <summary>
    /// แทรก step โหมด <paramref name="mode"/> ที่ตำแหน่ง <paramref name="at"/> (null / เกินจำนวน = ต่อท้าย)
    /// เครื่องไม่มีคำสั่ง insert → สร้าง step ใหม่ท้ายสุด แล้วคัดลอกค่า step k → k+1 จากท้ายมาหน้า แล้วตั้งโหมดใหม่ที่ตำแหน่ง at
    /// ทั้งหมดอยู่ใน step ที่ใช้งาน (ยังไม่ *SAV) — ผิดพลาด = recall memory เดิมกลับได้ / เก็บ snapshot ทุก step ที่ถูกเลื่อน
    /// </summary>
    public async Task<StepInsertResult> InsertStepAsync(string mode, int? at)
    {
        EnsureIdle();
        mode = Modes.Normalize(mode);
        if (!Modes.All.Contains(mode)) throw new UserException("ไม่รู้จักโหมด " + mode);
        return await ExecAsync("แทรก step", async (c, ct) =>
        {
            var (main, _) = await c.StepCountAsync(ct);
            if (main >= 60) throw new UserException("มี step ครบ 60 แล้ว");
            var pos = Math.Clamp(at ?? main + 1, 1, main + 1);
            var moving = new List<StepDefinition>();
            for (var k = pos; k <= main; k++) moving.Add(await c.ReadStepAsync(k, null, ct));
            if (moving.Any(s => s.SubCount > 0))
                throw new UserException("step ที่ต้องเลื่อนมี step ย่อย — แทรกที่ตำแหน่งนี้ไม่ได้ (แทรกที่หน้าเครื่อง)");
            foreach (var s in moving) host.AddSnapshot($"ก่อนแทรก step ที่ {pos} — step {s.Label} ({s.Mode})", s);

            var res = new StepInsertResult { At = pos, Mode = mode };
            // 1) สร้าง step ใหม่ท้ายสุด (ถ้าต้องเลื่อน ใช้โหมดของ step สุดท้าย เพราะจะคัดลอกทับอยู่แล้ว)
            var tailMode = moving.Count > 0 ? moving[^1].Mode : mode;
            var (path, value) = StepParamMap.CreateProbe(tailMode);
            var errs = await c.WriteCheckedAsync($"SAF:STEP{main + 1}:{Modes.Node(tailMode)}:{path} {value}", ct);
            var (main2, total2) = await c.StepCountAsync(ct);
            (StepMain, StepTotal) = (main2, total2);
            if (main2 <= main)
            {
                PublishStatus();
                res.Errors.AddRange(errs.Select(e => e.ToString()));
                res.Message = "เครื่องไม่สร้าง step ใหม่จากคำสั่ง SCPI — ให้เพิ่มที่หน้าเครื่อง (PROGRAM > NEW STEP)";
                res.Main = main2;
                res.Total = total2;
                return res;
            }

            // 2) เลื่อน step pos..main ลง 1 (จากท้ายมาหน้า ไม่ทับค่าที่ยังไม่ได้คัดลอก)
            for (var i = moving.Count - 1; i >= 0; i--)
            {
                var src = moving[i];
                var dst = src.Main + 1;
                var copyErrs = await CopyStepAsync(c, src, dst, ct);
                res.Errors.AddRange(copyErrs.Select(e => $"STEP {dst}: {e}"));
                if (Modes.Normalize(src.Mode) is "IWT" or "ICOMPARE")
                    res.Warnings.Add($"STEP {dst} ({src.Mode}) เลื่อนมาจาก STEP {src.Main} — ต้องทำ SAMPLE GET ใหม่ก่อนเทส");
            }

            // 3) step ใหม่ที่ตำแหน่ง pos
            if (moving.Count > 0)
            {
                var (pp, pv) = StepParamMap.CreateProbe(mode);
                var e3 = await c.WriteCheckedAsync($"SAF:STEP{pos}:{Modes.Node(mode)}:{pp} {pv}", ct);
                res.Errors.AddRange(e3.Select(e => $"STEP {pos}: {e}"));
                var now = Modes.Normalize(await c.Q($"SAF:STEP{pos}:MODE?", ct));
                if (now != mode) res.Errors.Add($"STEP {pos}: เครื่องยังเป็น {now} (ไม่เปลี่ยนเป็น {mode}) — เปลี่ยนโหมดที่หน้าเครื่อง");
                else if (Modes.Normalize(moving[0].Mode) == mode)
                    res.Warnings.Add($"STEP {pos} โหมดเดียวกับ step เดิม — ค่าที่เหลือเหมือน STEP {pos + 1} ตรวจ / แก้ก่อนใช้");
            }

            PublishStatus();
            res.Ok = res.Errors.Count == 0;
            res.Main = main2;
            res.Total = total2;
            res.Message = moving.Count == 0
                ? $"เพิ่ม STEP {pos} ({mode}) ต่อท้ายแล้ว — ตั้งค่าต่อได้เลย"
                : res.Ok ? $"แทรก STEP {pos} ({mode}) แล้ว — STEP {pos}-{main} เดิมเลื่อนเป็น {pos + 1}-{main + 1}"
                         : $"แทรก STEP {pos} แล้วแต่มีบางช่องคัดลอกไม่ได้ ({res.Errors.Count}) — ตรวจค่า หรือ \"โหลด\" memory เดิมกลับ";
            return res;
        });
    }

    /// <summary>คัดลอกค่าทุกช่องของ step src ไปที่ STEP dst (เขียน node ของโหมด src → เครื่องตั้งโหมดตาม) / คืนรายการช่องที่เขียนไม่ได้</summary>
    static async Task<List<string>> CopyStepAsync(Chroma19036Client c, StepDefinition src, int dst, CancellationToken ct)
    {
        var defs = StepParamMap.For(src.Mode);
        var node = Modes.Node(src.Mode);
        var cmds = new List<(string Path, string Cmd)>();
        foreach (var p in src.Params)
        {
            if (p.Error != null || string.IsNullOrWhiteSpace(p.Edit)) continue; // อ่านไม่ได้ / FW ไม่มีคำสั่ง
            var def = defs.FirstOrDefault(d => d.Path.Equals(p.Path, StringComparison.OrdinalIgnoreCase));
            if (def == null || def.Kind == ParamKind.ReadOnly || def.Path.StartsWith("CORR", StringComparison.OrdinalIgnoreCase)) continue;
            var chk = ParamValue.ToScpi(def, p.Edit);
            if (!chk.Ok) continue;
            cmds.Add((def.Path, $"SAF:STEP{dst}:{node}:{def.Path} {chk.Scpi}"));
        }
        if (cmds.Count == 0)
        {
            var (pp, pv) = StepParamMap.CreateProbe(src.Mode);
            cmds.Add((pp, $"SAF:STEP{dst}:{node}:{pp} {pv}"));
        }
        var errors = new List<string>();
        const int Chunk = 5; // ส่งทีละบรรทัดหลายคำสั่ง (เร็วกว่าทีละช่อง) — บรรทัดที่มี error ส่งใหม่ทีละคำสั่งเพื่อรู้ว่าช่องไหน
        for (var i = 0; i < cmds.Count; i += Chunk)
        {
            var part = cmds.Skip(i).Take(Chunk).ToList();
            var errs = await c.WriteCheckedAsync(string.Join(";:", part.Select(x => x.Cmd)), ct);
            if (errs.Count == 0) continue;
            foreach (var (path, cmd) in part)
            {
                var e2 = await c.WriteCheckedAsync(cmd, ct);
                if (e2.Count > 0) errors.Add($"{path}: {string.Join("; ", e2.Select(e => e.ToString()))}");
            }
        }
        var now = Modes.Normalize(await c.Q($"SAF:STEP{dst}:MODE?", ct));
        if (now != Modes.Normalize(src.Mode))
            throw new UserException($"STEP {dst}: เครื่องไม่เปลี่ยนโหมดเป็น {src.Mode} (ยังเป็น {now}) — หยุดแทรก ให้ \"โหลด\" memory เดิมกลับ แล้วแทรกที่หน้าเครื่อง");
        return errors;
    }

    /// <summary>เปลี่ยนโหมดการเทสของ STEP main (เขียนช่องแรกของโหมดใหม่ → เครื่องตั้งค่าใหม่ทั้ง step)</summary>
    public async Task<StepModeResult> ChangeStepModeAsync(int main, string mode)
    {
        EnsureIdle();
        mode = Modes.Normalize(mode);
        if (!Modes.All.Contains(mode)) throw new UserException("ไม่รู้จักโหมด " + mode);
        return await ExecAsync($"เปลี่ยนโหมด step {main}", async (c, ct) =>
        {
            var before = await c.ReadStepAsync(main, null, ct);
            if (before.SubCount > 0) throw new UserException($"STEP {main} มี step ย่อย — เปลี่ยนโหมดที่หน้าเครื่อง");
            if (Modes.Normalize(before.Mode) == mode) throw new UserException($"STEP {main} เป็น {mode} อยู่แล้ว");
            host.AddSnapshot($"ก่อนเปลี่ยนโหมด step {main} ({before.Mode} → {mode})", before);
            var (path, value) = StepParamMap.CreateProbe(mode);
            var errs = await c.WriteCheckedAsync($"SAF:STEP{main}:{Modes.Node(mode)}:{path} {value}", ct);
            var after = await c.ReadStepAsync(main, null, ct);
            var ok = Modes.Normalize(after.Mode) == mode;
            PublishStatus();
            return new StepModeResult
            {
                Ok = ok,
                From = before.Mode,
                To = mode,
                Step = after,
                Errors = errs.Select(e => e.ToString()).ToList(),
                Message = ok ? $"STEP {main}: {before.Mode} → {mode} แล้ว — ตั้งค่าใหม่ทั้ง step"
                             : $"เครื่องไม่เปลี่ยนโหมด STEP {main} จากคำสั่ง SCPI (ยังเป็น {after.Mode}) — เปลี่ยนที่หน้าเครื่อง",
            };
        });
    }

    public Task<List<ProgramInfo>> ReadProgramsAsync(int from, int count)
    {
        EnsureIdle();
        from = Math.Clamp(from, 1, 200);
        count = Math.Clamp(count, 1, 50);
        return ExecAsync("อ่านรายชื่อ memory", (c, ct) => c.ReadProgramsAsync(from, count, ct), interruptible: true);
    }

    public async Task<RecallResult> RecallProgramAsync(int n)
    {
        EnsureIdle();
        if (n is < 1 or > 200) throw new UserException("หมายเลข memory ต้องเป็น 1 - 200");
        return await ExecAsync("recall", async (c, ct) =>
        {
            var errs = await c.WriteCheckedAsync($"*RCL {n}", ct);
            var (m, t) = await c.StepCountAsync(ct);
            (StepMain, StepTotal) = (m, t);
            StepsCache = null;
            PublishStatus();
            return new RecallResult(errs.Count == 0, errs.Select(e => e.ToString()).ToList(), m, t);
        });
    }

    public async Task<SaveResult> SaveProgramAsync(int n, string? name)
    {
        EnsureIdle();
        if (n is < 1 or > 200) throw new UserException("หมายเลข memory ต้องเป็น 1 - 200");
        string? nameScpi = null;
        if (!string.IsNullOrWhiteSpace(name))
        {
            var check = ParamValue.ToScpi(new ParamDef("NAME", "Name", ParamKind.Text, MaxLen: 20), name);
            if (!check.Ok) throw new UserException("ชื่อ: " + check.Error);
            nameScpi = check.Scpi;
        }
        return await ExecAsync($"บันทึกลง memory {n}", async (c, ct) =>
        {
            var steps = await c.ReadAllStepsAsync(ct);
            host.AddSnapshot($"ก่อนบันทึกลง memory {n}", steps);
            c.YieldToken.ThrowIfCancellationRequested();
            var errs = await c.WriteCheckedAsync($"*SAV {n}", ct);
            if (nameScpi != null) errs.AddRange(await c.WriteCheckedAsync($"MEM:STAT:DEF {nameScpi},{n}", ct));
            var check = await c.ReadProgramsAsync(n, 1, ct);
            return new SaveResult(errs.Count == 0, errs.Select(e => e.ToString()).ToList(), check.FirstOrDefault());
        }, interruptible: true);
    }

    // ======================================================================
    // System
    // ======================================================================

    public async Task<object> ReadSystemAsync()
    {
        EnsureIdle();
        return await ExecAsync("อ่านค่าตั้งเครื่อง", async (c, ct) =>
        {
            var list = await c.ReadParamsAsync(SystemParamMap.All, SystemParamMap.All.Select(p => p.Path + "?").ToList(), ct);
            Func = Scpi.Unquote(list.FirstOrDefault(x => x.Path == "FUNC")?.Raw ?? Func);
            AfterFail = list.FirstOrDefault(x => x.Path == "SYST:TCON:FAIL:OPER")?.Raw ?? AfterFail;
            PublishStatus();
            return (object)new { @params = list };
        }, interruptible: true);
    }

    public async Task<object> WriteSystemAsync(Dictionary<string, string> values)
    {
        EnsureIdle();
        if (values.Count == 0) throw new UserException("ไม่มีค่าที่เปลี่ยน");
        return await ExecAsync("เขียนค่าตั้งเครื่อง", async (c, ct) =>
        {
            var results = await c.WriteParamsAsync(SystemParamMap.All, p => p.Path, values, ct);
            Func = Scpi.Unquote(await c.QSafe("FUNC?", ct) ?? Func);
            AfterFail = await c.QSafe("SYST:TCON:FAIL:OPER?", ct) ?? AfterFail;
            PublishStatus();
            return (object)new { results };
        });
    }
}
