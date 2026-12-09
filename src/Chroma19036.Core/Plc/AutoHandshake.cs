using System.Diagnostics;
using Chroma19036.Core.Runtime;

namespace Chroma19036.Core.Plc;

/// <summary>สิ่งที่ handshake ต้องใช้จากฝั่งเครื่องเทส (Station ต่อเข้ากับ TesterEngine + โหมด)</summary>
public interface IAutoTester
{
    bool IsAutoMode { get; }
    bool ChromaConnected { get; }
    bool TesterBusy { get; }
    /// <summary>memory ที่โหลดอยู่ (0 = ไม่ทราบ)</summary>
    int MemoryNo { get; }
    /// <summary>ส่ง SAF:STAR ผ่านคิวด่วน (เหมือน START ปกติ) — คืนเลข run</summary>
    Task<long> StartFromPlcAsync();
    Task StopFromPlcAsync(string reason);
    void Log(string text, bool error = false);
}

public enum HandshakeState { Idle, Rejected, Starting, Running, WaitAck }

/// <summary>
/// Handshake โหมด Auto (CLAUDE.md):
///  1. start 0→1 → ตรวจ Auto / ว่าง / ต่อ Chroma ได้ / ไม่มี done ค้าง — ไม่ผ่าน = error 1 + failCode 90xx รอ start = 0
///  2. busy 1, done 0, result 0 → SAF:STAR → ต้องเห็น RUNNING ภายใน startToRunningMs (ไม่งั้น 9004)
///  3. จบ → result / failStep / failCode / memoryNo (เขียนก่อน done เสมอ)
///  4. done 1, busy 0 → รอ start = 0 ภายใน doneAckMs (เกิน = 9005) → done 0
///  5. stop = 1 เมื่อไรก็ได้ → SAF:STOP (ผลรอบนั้น = ABORT)
/// เรียก TickAsync ทุก pollMs จาก loop เดียว (ไม่ thread-safe เอง) — ผลจากเครื่องเข้ามาทาง OnRunningObserved / OnRunFinished
/// </summary>
public sealed class AutoHandshake
{
    public const int ErrNotAuto = 9001;
    public const int ErrBusy = 9002;
    public const int ErrNoChroma = 9003;
    public const int ErrNotRunning = 9004;
    public const int ErrNoAck = 9005;
    public const int ErrReadResult = 9006;

    readonly PlcConfig cfg;
    readonly IPlcIo io;
    readonly IAutoTester tester;
    readonly PlcOutputs outputs;

    bool? prevStart;
    bool prevStop;
    Task<long>? startTask;
    long runId;
    readonly Stopwatch stateTimer = new();
    bool stopSent;
    bool ackTimeoutRaised;
    RunCompletion? pendingCompletion;
    volatile bool runningSeen;
    readonly object sync = new();

    public AutoHandshake(PlcConfig cfg, IPlcIo io, IAutoTester tester)
    {
        this.cfg = cfg;
        this.io = io;
        this.tester = tester;
        outputs = new PlcOutputs(cfg.Signals);
    }

    public HandshakeState State { get; private set; } = HandshakeState.Idle;
    public bool Start { get; private set; }
    public bool StopBit { get; private set; }
    public PlcOutputs Outputs => outputs;
    /// <summary>ว่างจริง (ไม่มีรอบที่ PLC สั่งค้าง) — ใช้ตอนสลับโหมด / แก้ config</summary>
    public bool IsIdle => State is HandshakeState.Idle or HandshakeState.Rejected;

    public event Action? Changed;

    // ======================================================================
    // จากฝั่งเครื่องเทส (thread อื่น)
    // ======================================================================

    public void OnRunningObserved(RunContext ctx)
    {
        if (ctx.Source == "PLC") runningSeen = true;
    }

    public void OnRunFinished(RunCompletion done)
    {
        if (done.Run.Source != "PLC") return;
        lock (sync) pendingCompletion = done;
    }

    // ======================================================================
    // การเชื่อมต่อ PLC
    // ======================================================================

    /// <summary>ต่อ PLC ได้ใหม่: ไม่รู้ค่า start เดิม (กันขอบขึ้นปลอม) + เขียน output ทุกตัวใหม่</summary>
    public void OnReconnected()
    {
        prevStart = null;
        outputs.MarkAllDirty();
    }

    /// <summary>PLC หลุด: ถ้ามีรอบที่ PLC สั่งอยู่ → STOP (สัญญาณ stop จาก PLC มาไม่ถึงแล้ว)</summary>
    public void OnDisconnected()
    {
        if (State is HandshakeState.Starting or HandshakeState.Running && !stopSent)
        {
            stopSent = true;
            tester.Log("PLC หลุดระหว่างเทส (โหมด Auto) → สั่ง STOP", true);
            _ = StopSafeAsync("PLC หลุดระหว่างเทส");
        }
    }

    async Task StopSafeAsync(string reason)
    {
        try { await tester.StopFromPlcAsync(reason); }
        catch (Exception e) { tester.Log("ส่ง STOP ไม่ได้: " + e.Message, true); }
    }

    // ======================================================================
    // loop
    // ======================================================================

    public async Task TickAsync(CancellationToken ct)
    {
        var sig = cfg.Signals;
        var start = await io.ReadBitAsync(sig.Start!, ct);
        var stop = sig.Stop != null && await io.ReadBitAsync(sig.Stop, ct);
        var changed = start != Start || stop != StopBit;
        Start = start;
        StopBit = stop;

        // 5. stop = 1 → SAF:STOP ทันที (ขอบขึ้น หรือค้างไว้ระหว่างรอบที่ PLC สั่ง)
        if (stop && (!prevStop || (State is HandshakeState.Starting or HandshakeState.Running && !stopSent)))
        {
            if (State is HandshakeState.Starting or HandshakeState.Running) stopSent = true;
            if (State is HandshakeState.Starting or HandshakeState.Running || tester.TesterBusy)
            {
                tester.Log("PLC สั่ง STOP");
                _ = StopSafeAsync("PLC สั่ง STOP");
            }
        }
        prevStop = stop;

        var rising = prevStart == false && start;
        prevStart = start;

        var before = State;
        switch (State)
        {
            case HandshakeState.Idle:
                if (rising) HandleStartRequest(stop);
                break;

            case HandshakeState.Rejected:
                if (!start)
                {
                    outputs.Error = false; // error เคลียร์เมื่อ PLC reset start
                    State = HandshakeState.Idle;
                }
                break;

            case HandshakeState.Starting:
                CheckStartTask();
                break;

            case HandshakeState.Running:
                CheckRunning();
                break;

            case HandshakeState.WaitAck:
                if (!start)
                {
                    outputs.Done = false;
                    if (ackTimeoutRaised) outputs.Error = false;
                    State = HandshakeState.Idle;
                }
                else if (!ackTimeoutRaised && stateTimer.ElapsedMilliseconds > cfg.Timeouts.DoneAckMs)
                {
                    ackTimeoutRaised = true;
                    tester.Log($"PLC ไม่ reset Start ภายใน {cfg.Timeouts.DoneAckMs} ms → error {ErrNoAck}", true);
                    outputs.FailCode = ErrNoAck;
                    outputs.Error = true;
                }
                break;
        }

        await outputs.FlushAsync(io, ct);
        if (changed || before != State || outputs.LastFlushChanged) Changed?.Invoke();
    }

    void HandleStartRequest(bool stopHeld)
    {
        int code = 0;
        string why = "";
        if (!tester.IsAutoMode) (code, why) = (ErrNotAuto, "ไม่ใช่โหมด Auto");
        else if (!tester.ChromaConnected) (code, why) = (ErrNoChroma, "ต่อ Chroma ไม่ได้");
        else if (tester.TesterBusy || stopHeld || outputs.Done) (code, why) = (ErrBusy, stopHeld ? "PLC ยังกด Stop ค้าง" : "เครื่องไม่ว่าง");
        if (code != 0)
        {
            Reject(code, "PLC สั่ง Start แต่" + why);
            return;
        }

        // 2. busy 1, done 0, result 0 → SAF:STAR
        outputs.Result = 0;
        outputs.FailStep = 0;
        outputs.FailCode = 0;
        outputs.Error = false;
        outputs.Done = false;
        outputs.Busy = true;
        lock (sync) pendingCompletion = null;
        runningSeen = false;
        stopSent = false;
        ackTimeoutRaised = false;
        tester.Log("PLC สั่ง Start → เริ่มเทส");
        startTask = tester.StartFromPlcAsync();
        stateTimer.Restart();
        State = HandshakeState.Starting;
    }

    void Reject(int code, string message)
    {
        tester.Log($"{message} → error {code}", true);
        outputs.Busy = false;
        outputs.FailCode = code;
        outputs.Error = true;
        State = HandshakeState.Rejected;
    }

    void CheckStartTask()
    {
        var t = startTask;
        if (t == null || !t.IsCompleted)
        {
            // คิว START ช้าผิดปกติ (ไม่ควรเกิด) — ให้ timeout เดียวกับรอ RUNNING
            if (stateTimer.ElapsedMilliseconds > cfg.Timeouts.StartToRunningMs + 5000 && !stopSent)
            {
                stopSent = true;
                _ = StopSafeAsync("สั่งเริ่มแล้วเครื่องไม่ตอบ");
            }
            return;
        }
        startTask = null;
        if (t.IsCompletedSuccessfully)
        {
            runId = t.Result;
            stateTimer.Restart();
            State = HandshakeState.Running;
            CheckRunning();
            return;
        }
        var e = t.Exception?.GetBaseException();
        var code = e switch
        {
            NotConnectedException => ErrNoChroma,
            Transport.ScpiConnectionException or Transport.ScpiTimeoutException => ErrNoChroma,
            StateConflictException => ErrBusy,
            _ => ErrNotRunning,
        };
        RunCompletion? aborted;
        lock (sync)
        {
            aborted = pendingCompletion;
            pendingCompletion = null;
        }
        if (aborted is { Result: "Aborted" } && stopSent)
        {
            // PLC กด Stop ระหว่างรอคิว START → ไม่ได้ส่ง SAF:STAR — ตอบเป็น ABORT ตามปกติ
            runId = aborted.Run.RunId ?? 0;
            WriteResult(aborted);
            return;
        }
        Reject(code, "เริ่มเทสไม่ได้: " + (e?.Message ?? "?"));
    }

    void CheckRunning()
    {
        RunCompletion? done;
        lock (sync)
        {
            done = pendingCompletion;
            if (done != null && done.Run.RunId != runId) done = null;
            if (done != null) pendingCompletion = null;
        }
        if (done != null)
        {
            WriteResult(done);
            return;
        }
        if (!runningSeen && stateTimer.ElapsedMilliseconds > cfg.Timeouts.StartToRunningMs)
        {
            // 9004: สั่งเริ่มแล้วเครื่องไม่ RUNNING → STOP กันไว้ แล้วไม่ส่งผลรอบนี้ให้ PLC (state ไม่ใช่ Running แล้ว)
            if (!stopSent)
            {
                stopSent = true;
                _ = StopSafeAsync("สั่งเริ่มแล้วเครื่องไม่ RUNNING");
            }
            Reject(ErrNotRunning, $"สั่งเริ่มแล้วเครื่องไม่ RUNNING ภายใน {cfg.Timeouts.StartToRunningMs} ms");
        }
    }

    void WriteResult(RunCompletion done)
    {
        // 3. result / failStep / failCode / memoryNo ก่อน → 4. done 1, busy 0 (PlcOutputs เขียนค่าตัวเลขก่อน bit เสมอ)
        var (step, code, _) = RunSummary.FirstFail(done.Steps);
        var readFailed = done.Result == "Error" && done.Steps.Count == 0;
        outputs.Result = RunSummary.PlcResult(done.Result);
        outputs.FailStep = step;
        outputs.FailCode = readFailed ? ErrReadResult : code;
        outputs.MemoryNo = tester.MemoryNo;
        if (readFailed) outputs.Error = true;
        outputs.Done = true;
        outputs.Busy = false;
        tester.Log($"ผลเทส → PLC: result {outputs.Result}, failStep {step}, failCode {outputs.FailCode}");
        stateTimer.Restart();
        State = HandshakeState.WaitAck;
    }
}

/// <summary>
/// ค่าที่ต้องการให้ PLC เห็น (shadow) — เขียนเฉพาะตัวที่เปลี่ยน, ต่อ PLC ใหม่ = เขียนทุกตัวใหม่
/// ลำดับ: ค่าตัวเลข (result, failStep, failCode, memoryNo) ก่อน แล้วค่อย bit (error, busy, done)
/// </summary>
public sealed class PlcOutputs
{
    readonly PlcSignals sig;
    readonly Dictionary<string, long> written = new();
    bool allDirty = true;

    public PlcOutputs(PlcSignals sig) => this.sig = sig;

    public int Result { get; set; }
    public int FailStep { get; set; }
    public int FailCode { get; set; }
    public int MemoryNo { get; set; }
    public bool Busy { get; set; }
    public bool Done { get; set; }
    public bool Error { get; set; }
    public bool LastFlushChanged { get; private set; }

    public void MarkAllDirty() => allDirty = true;

    public async Task FlushAsync(IPlcIo io, CancellationToken ct)
    {
        LastFlushChanged = false;
        var force = allDirty;
        async Task Put(string name, PlcAddress? a, long v, bool bit)
        {
            if (a == null) return;
            if (!force && written.TryGetValue(name, out var old) && old == v) return;
            written.Remove(name); // ถ้าเขียนไม่สำเร็จ รอบหน้าเขียนใหม่
            if (bit) await io.WriteBitAsync(a, v != 0, ct);
            else await io.WriteValueAsync(a, v, ct);
            written[name] = v;
            LastFlushChanged = true;
        }
        await Put("result", sig.Result, Result, false);
        await Put("failStep", sig.FailStep, FailStep, false);
        await Put("failCode", sig.FailCode, FailCode, false);
        await Put("memoryNo", sig.MemoryNo, MemoryNo, false);
        await Put("error", sig.Error, Error ? 1 : 0, true);
        // busy ขึ้นก่อน done ลง / done ขึ้นก่อน busy ลง — PLC ไม่เห็นช่วงที่ทั้งคู่เป็น 0 กลางรอบ
        if (Busy)
        {
            await Put("busy", sig.Busy, 1, true);
            await Put("done", sig.Done, Done ? 1 : 0, true);
        }
        else
        {
            await Put("done", sig.Done, Done ? 1 : 0, true);
            await Put("busy", sig.Busy, 0, true);
        }
        allDirty = false;
    }
}
