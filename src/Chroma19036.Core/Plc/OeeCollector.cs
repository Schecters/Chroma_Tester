namespace Chroma19036.Core.Plc;

/// <summary>สรุป OEE 1 นาที (ส่งขึ้น server เป็น event oee_minute)</summary>
public sealed class OeeMinute
{
    /// <summary>ต้นนาที (เวลาเครื่อง)</summary>
    public DateTimeOffset Minute { get; init; }
    public double RunSec { get; set; }
    public double StopSec { get; set; }
    public double AlarmSec { get; set; }
    public double PlannedStopSec { get; set; }
    public long TotalDelta { get; set; }
    public long OkDelta { get; set; }
    public long NgDelta { get; set; }
    public Dictionary<string, double> AlarmCodes { get; } = new();
    public int TesterPass { get; set; }
    public int TesterFail { get; set; }
    public long? IdealCtMs { get; set; }
}

/// <summary>
/// อ่าน address OEE ของ PLC ทุก oeePollMs แล้วรวมเป็นรายนาที
///  - เวลาแต่ละช่วงนับตามสถานะ ณ ตอนอ่าน: plannedStop > alarm > run > stop
///  - counter (total / ok / ng) ใช้ส่วนต่าง — ค่าลดลง (PLC reset) = นับจากค่าใหม่
///  - PLC หลุด = ช่วงนั้นไม่ถูกนับ
/// </summary>
public sealed class OeeCollector
{
    readonly PlcOee oee;
    readonly int pollMs;
    OeeMinute? current;
    DateTimeOffset? lastSample;
    long? lastTotal, lastOk, lastNg;
    int pendingPass, pendingFail;
    readonly object sync = new();

    public OeeCollector(PlcOee oee, int pollMs)
    {
        this.oee = oee;
        this.pollMs = pollMs;
    }

    public event Action<OeeMinute>? MinuteCompleted;

    public bool LastRun { get; private set; }
    public bool LastAlarm { get; private set; }
    public bool LastPlannedStop { get; private set; }
    public long LastAlarmCode { get; private set; }

    /// <summary>ผลเทสของเครื่อง Chroma (นับลงนาทีที่จบ)</summary>
    public void RecordTesterResult(bool pass)
    {
        lock (sync)
        {
            if (pass) pendingPass++;
            else pendingFail++;
        }
    }

    public void OnDisconnected() => lastSample = null;

    public async Task SampleAsync(IPlcIo io, DateTimeOffset now, CancellationToken ct)
    {
        async Task<bool> Bit(PlcAddress? a) => a != null && await io.ReadBitAsync(a, ct);
        async Task<long?> Val(PlcAddress? a) => a == null ? null : await io.ReadValueAsync(a, ct);

        var run = await Bit(oee.Run);
        var alarm = await Bit(oee.Alarm);
        var planned = await Bit(oee.PlannedStop);
        var alarmCode = await Val(oee.AlarmCode) ?? 0;
        var total = await Val(oee.Total);
        var ok = await Val(oee.Ok);
        var ng = await Val(oee.Ng);
        var ideal = await Val(oee.IdealCtMs);
        (LastRun, LastAlarm, LastPlannedStop, LastAlarmCode) = (run, alarm, planned, alarmCode);

        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset);
        if (current != null && current.Minute != minute) Emit();
        current ??= new OeeMinute { Minute = minute };

        if (lastSample is { } prev)
        {
            var dt = Math.Clamp((now - prev).TotalSeconds, 0, Math.Max(3.0 * pollMs / 1000, 3));
            if (planned) current.PlannedStopSec += dt;
            else if (alarm)
            {
                current.AlarmSec += dt;
                if (alarmCode != 0)
                {
                    var k = alarmCode.ToString();
                    current.AlarmCodes[k] = current.AlarmCodes.GetValueOrDefault(k) + dt;
                }
            }
            else if (run) current.RunSec += dt;
            else current.StopSec += dt;
        }
        lastSample = now;

        static long Delta(long? cur, ref long? last)
        {
            if (cur == null) return 0;
            var d = last == null ? 0 : cur.Value >= last.Value ? cur.Value - last.Value : cur.Value;
            last = cur;
            return d;
        }
        current.TotalDelta += Delta(total, ref lastTotal);
        current.OkDelta += Delta(ok, ref lastOk);
        current.NgDelta += Delta(ng, ref lastNg);
        if (ideal != null) current.IdealCtMs = ideal;
    }

    void Emit()
    {
        var m = current!;
        current = null;
        lock (sync)
        {
            m.TesterPass = pendingPass;
            m.TesterFail = pendingFail;
            pendingPass = pendingFail = 0;
        }
        // Dashboard เก็บเป็นวินาทีเต็ม (ตัดทศนิยม) → ปัดให้ใกล้ที่สุดก่อนส่ง
        m.RunSec = Math.Round(m.RunSec);
        m.StopSec = Math.Round(m.StopSec);
        m.AlarmSec = Math.Round(m.AlarmSec);
        m.PlannedStopSec = Math.Round(m.PlannedStopSec);
        foreach (var k in m.AlarmCodes.Keys.ToList()) m.AlarmCodes[k] = Math.Round(m.AlarmCodes[k]);
        MinuteCompleted?.Invoke(m);
    }
}
