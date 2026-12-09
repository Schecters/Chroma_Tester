using System.Net;
using System.Text.Json.Serialization;

namespace Chroma19036.Core.Plc;

/// <summary>address ของสัญญาณ 1 ตัว: M = coil · D = register 16 bit · D32 = 2 register (low word ก่อน)</summary>
public sealed class PlcAddress
{
    public string Type { get; set; } = "M";
    public int Addr { get; set; }

    public PlcAddress() { }

    public PlcAddress(string type, int addr)
    {
        Type = type;
        Addr = addr;
    }

    [JsonIgnore] public bool IsCoil => Type.Equals("M", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsD32 => Type.Equals("D32", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"{Type.ToUpperInvariant()}{Addr}";
}

public sealed class PlcSignals
{
    public PlcAddress? Start { get; set; } = new("M", 100);
    public PlcAddress? Stop { get; set; } = new("M", 104);
    public PlcAddress? Busy { get; set; } = new("M", 101);
    public PlcAddress? Done { get; set; } = new("M", 102);
    public PlcAddress? Error { get; set; } = new("M", 103);
    public PlcAddress? Result { get; set; } = new("D", 200);
    public PlcAddress? FailStep { get; set; } = new("D", 201);
    public PlcAddress? FailCode { get; set; } = new("D", 202);
    public PlcAddress? MemoryNo { get; set; } = new("D", 203);
    public PlcAddress? Heartbeat { get; set; } = new("D", 210);
}

public sealed class PlcOee
{
    public PlcAddress? Run { get; set; } = new("M", 300);
    public PlcAddress? Alarm { get; set; } = new("M", 301);
    public PlcAddress? PlannedStop { get; set; } = new("M", 302);
    public PlcAddress? AlarmCode { get; set; } = new("D", 300);
    public PlcAddress? Total { get; set; } = new("D32", 310);
    public PlcAddress? Ok { get; set; } = new("D32", 312);
    public PlcAddress? Ng { get; set; } = new("D32", 314);
    public PlcAddress? IdealCtMs { get; set; } = new("D", 320);
}

public sealed class PlcTimeouts
{
    public int StartToRunningMs { get; set; } = 3000;
    public int DoneAckMs { get; set; } = 10000;
}

/// <summary>ค่าตั้ง PLC Delta (Dashboard ส่งมาทาง PUT /api/v1/config/plc) — JSON ตาม CLAUDE.md</summary>
public sealed class PlcConfig
{
    /// <summary>ว่าง = ไม่ใช้ PLC</summary>
    public string Ip { get; set; } = "192.168.1.10";
    public int Port { get; set; } = 502;
    public int UnitId { get; set; } = 1;
    public string Series { get; set; } = "DVP";
    /// <summary>Delta DVP: M0 = coil 0x0800</summary>
    public int MCoilBase { get; set; } = 2048;
    /// <summary>Delta DVP: D0 = holding register 0x1000</summary>
    public int DRegBase { get; set; } = 4096;
    public int PollMs { get; set; } = 100;
    public int OeePollMs { get; set; } = 1000;
    public PlcSignals Signals { get; set; } = new();
    /// <summary>null = ไม่เก็บ OEE</summary>
    public PlcOee? Oee { get; set; } = new();
    public PlcTimeouts Timeouts { get; set; } = new();

    [JsonIgnore] public bool Enabled => !string.IsNullOrWhiteSpace(Ip);

    public ushort CoilAddress(PlcAddress a) => (ushort)(MCoilBase + a.Addr);
    public ushort RegisterAddress(PlcAddress a) => (ushort)(DRegBase + a.Addr);

    /// <summary>ตรวจค่า — คืนรายการข้อผิดพลาด (ภาษาไทย) ว่าง = ใช้ได้</summary>
    public List<string> Validate()
    {
        var errs = new List<string>();
        if (Enabled && !IPAddress.TryParse(Ip.Trim(), out _)) errs.Add("ip ไม่ถูกต้อง");
        if (Port is < 1 or > 65535) errs.Add("port ต้องอยู่ระหว่าง 1 - 65535");
        if (UnitId is < 0 or > 255) errs.Add("unitId ต้องอยู่ระหว่าง 0 - 255");
        if (MCoilBase is < 0 or > 65535) errs.Add("mCoilBase ต้องอยู่ระหว่าง 0 - 65535");
        if (DRegBase is < 0 or > 65535) errs.Add("dRegBase ต้องอยู่ระหว่าง 0 - 65535");
        if (PollMs is < 20 or > 5000) errs.Add("pollMs ต้องอยู่ระหว่าง 20 - 5000");
        if (OeePollMs is < 200 or > 60000) errs.Add("oeePollMs ต้องอยู่ระหว่าง 200 - 60000");
        if (Timeouts == null) errs.Add("ไม่มี timeouts");
        else
        {
            if (Timeouts.StartToRunningMs is < 500 or > 60000) errs.Add("timeouts.startToRunningMs ต้องอยู่ระหว่าง 500 - 60000");
            if (Timeouts.DoneAckMs is < 500 or > 600000) errs.Add("timeouts.doneAckMs ต้องอยู่ระหว่าง 500 - 600000");
        }
        if (Signals == null)
        {
            errs.Add("ไม่มี signals");
            return errs;
        }

        void Check(string name, PlcAddress? a, bool required, bool bit)
        {
            if (a == null)
            {
                if (required) errs.Add($"ต้องมี {name}");
                return;
            }
            var t = (a.Type ?? "").ToUpperInvariant();
            if (t is not ("M" or "D" or "D32")) errs.Add($"{name}: type ต้องเป็น M / D / D32");
            else if (bit && t == "D32") errs.Add($"{name}: สัญญาณ on/off ใช้ M หรือ D");
            else if (!bit && t == "M") errs.Add($"{name}: ค่าตัวเลขใช้ D หรือ D32");
            var max = (t == "M" ? 65535 - MCoilBase : 65535 - DRegBase) - (t == "D32" ? 1 : 0);
            if (a.Addr < 0 || a.Addr > max) errs.Add($"{name}: addr {a.Addr} เกินช่วง (0 - {Math.Max(0, max)})");
            a.Type = t;
        }

        Check("signals.start", Signals.Start, true, true);
        Check("signals.stop", Signals.Stop, false, true);
        Check("signals.busy", Signals.Busy, true, true);
        Check("signals.done", Signals.Done, true, true);
        Check("signals.error", Signals.Error, true, true);
        Check("signals.result", Signals.Result, true, false);
        Check("signals.failStep", Signals.FailStep, false, false);
        Check("signals.failCode", Signals.FailCode, false, false);
        Check("signals.memoryNo", Signals.MemoryNo, false, false);
        Check("signals.heartbeat", Signals.Heartbeat, false, false);
        if (Oee != null)
        {
            Check("oee.run", Oee.Run, false, true);
            Check("oee.alarm", Oee.Alarm, false, true);
            Check("oee.plannedStop", Oee.PlannedStop, false, true);
            Check("oee.alarmCode", Oee.AlarmCode, false, false);
            Check("oee.total", Oee.Total, false, false);
            Check("oee.ok", Oee.Ok, false, false);
            Check("oee.ng", Oee.Ng, false, false);
            Check("oee.idealCtMs", Oee.IdealCtMs, false, false);
        }
        return errs;
    }
}
