namespace Chroma19036.Core.Protocol;

/// <summary>
/// พารามิเตอร์ของแต่ละโหมด (คู่มือ 4.7.3 และคำสั่ง SAF:STEP&lt;n&gt;:&lt;MODE&gt;:... ใน 7.5.3)
/// หน่วยเป็น SI ตามที่เครื่องรับ (V, A, Ω, s, F, H)
/// </summary>
public static class StepParamMap
{
    static readonly string[] Off = { "OFF" };
    static readonly string[] Cont = { "CONTinue" };

    static ParamDef N(string path, string label, string unit, double? min, double? max, string sec, string[]? tokens = null, string? note = null) =>
        new(path, label, ParamKind.Number, unit, min, max, tokens, Section: sec, Note: note);

    static ParamDef I(string path, string label, double? min, double? max, string sec, string[]? tokens = null, string unit = "") =>
        new(path, label, ParamKind.Int, unit, min, max, tokens, Section: sec);

    static ParamDef Pct(string path, string label, string sec) =>
        new(path, label, ParamKind.Number, "", 0.001, 0.999, Off, Section: sec, Percent: true, Note: "0.1% ~ 99.9%");

    static ParamDef Ch(string path, string label, string sec = "Channel") =>
        new(path, label, ParamKind.Channel, Section: sec, Note: "เช่น (@1(1,3)) = Internal CH1, CH3 / (@2(1:4)) = Scanner1 CH1-4");

    static ParamDef B(string path, string label, string sec) => new(path, label, ParamKind.Bool, Section: sec);

    static ParamDef C(string path, string label, string sec, params string[] choices) =>
        new(path, label, ParamKind.Choice, Choices: choices, Section: sec);

    static ParamDef T(string path, string label, string sec, int maxLen) =>
        new(path, label, ParamKind.Text, Section: sec, MaxLen: maxLen);

    static ParamDef G(int n, string sec) =>
        new($"CHAN:GRO{n}", $"Group {n} (high,low)", ParamKind.Group, Section: sec, Note: "0 = ไม่ใช้, 1-10 internal, 101-116 scanner1, 201-216 scanner2");

    static ParamDef R(string path, string label, string sec, string? note = null) =>
        new(path, label, ParamKind.ReadOnly, Section: sec, Note: note);

    static IEnumerable<ParamDef> Hfcc() => new[]
    {
        N("CST", "Cs (HFCC)", "F", 0, 100e-12, "HFCC", Off, "OFF = ไม่ตรวจ contact"),
        N("LIM:OPEN", "Open", "", null, null, "HFCC"),
        N("LIM:SHOR", "Short", "", null, null, "HFCC", Off),
    };

    static IEnumerable<ParamDef> HiLo() => new[] { Ch("CHAN:HIGH", "HIGH (HV)"), Ch("CHAN:LOW", "LOW (RTN)") };

    static IEnumerable<ParamDef> Impulse(double pulseMax) => new[]
    {
        N("LEV", "Voltage", "V", 100, 6000, "Output"),
        I("WIDT", "Width (sampling)", 1, 11, "Output"),
        N("PULS", "Pulse (judge.dummy)", "", 1.0, pulseMax, "Output", note: "เช่น 6.3 = judge 6, dummy 3"),
        I("AREA:SCOP:BEG", "Area begin", 1, 512, "Area"),
        I("AREA:SCOP:END", "Area end", 1, 512, "Area"),
        Pct("AREA:LIM:PLUS", "Area LIMIT+", "Area"),
        Pct("AREA:LIM:MIN", "Area LIMIT-", "Area"),
        I("DAR:SCOP:BEG", "Dif-Area begin", 1, 512, "Dif-Area"),
        I("DAR:SCOP:END", "Dif-Area end", 1, 512, "Dif-Area"),
        Pct("DAR:LIM", "Dif-Area LIMIT", "Dif-Area"),
        I("FLUT:SCOP:BEG", "Flutter begin", 1, 512, "Flutter"),
        I("FLUT:SCOP:END", "Flutter end", 1, 512, "Flutter"),
        I("FLUT:LIM", "Flutter LIMIT", 1, 9999, "Flutter", Off),
        // คู่มือ 7-59: ค่า Flutter / Laplac ของ SAMPLE waveform (หน้าเครื่องแสดงเป็น (xxx) ตอนตั้ง LIMIT+) ใช้อ้างอิงตั้ง LIMIT
        R("CORR:FLUT", "Sample Flutter", "Flutter", "ค่าของชิ้นงาน Sample — ตั้ง LIMIT+ สูงกว่านี้เล็กน้อย"),
        I("LAPL:SCOP:BEG", "Laplac begin", 1, 512, "Laplac"),
        I("LAPL:SCOP:END", "Laplac end", 1, 512, "Laplac"),
        I("LAPL:LIM", "Laplac LIMIT", 1, 9999, "Laplac", Off),
        R("CORR:LAPL", "Sample Laplac", "Laplac", "ค่าของชิ้นงาน Sample (FW 3.02 ขึ้นไป)"),
    };

    static readonly Dictionary<string, ParamDef[]> Map = new()
    {
        ["AC"] = new[]
        {
            N("LEV", "Voltage", "V", 50, 5000, "Output"),
            N("LIM:HIGH", "High (leakage)", "A", 1e-6, 0.12, "Limit", note: "เกิน 4kV สูงสุด 100mA"),
            N("LIM:LOW", "Low", "A", 1e-6, 0.12, "Limit", Off),
            N("LIM:ARC", "ARC", "A", 1e-3, 0.02, "Limit", Off),
            N("LIM:REAL", "Real current high", "A", 1e-6, 0.12, "Limit", Off),
            N("TIME:RAMP", "Ramp", "s", 0.1, 999, "Time", Off),
            N("TIME:TEST", "Test", "s", 0.3, 999, "Time", Cont, "CONT = เทสไม่หยุดจนกด STOP"),
            N("TIME:FALL", "Fall", "s", 0.1, 999, "Time", Off),
        }.Concat(Hfcc()).Concat(HiLo()).ToArray(),

        ["DC"] = new[]
        {
            N("LEV", "Voltage", "V", 50, 6000, "Output"),
            N("LIM:HIGH", "High (leakage)", "A", 1e-7, 0.02, "Limit"),
            N("LIM:LOW", "Low", "A", 1e-7, 0.02, "Limit", Off),
            N("LIM:ARC", "ARC", "A", 1e-3, 0.01, "Limit", Off),
            N("LIM:ARC:RLEV", "ARC (ramp)", "A", 1e-3, 0.01, "Limit", new[] { "DEFault" }, "DEF = เท่ากับ ARC"),
            N("TIME:RAMP", "Ramp", "s", 0.1, 999, "Time", Off),
            N("TIME:DWEL", "Dwell", "s", 0.1, 999, "Time", Off),
            N("TIME:TEST", "Test", "s", 0.3, 999, "Time", Cont, "CONT = เทสไม่หยุดจนกด STOP"),
            N("TIME:FALL", "Fall", "s", 0.1, 999, "Time", Off),
        }.Concat(Hfcc()).Concat(HiLo()).ToArray(),

        ["IR"] = new[]
        {
            N("LEV", "Voltage", "V", 50, 5000, "Output"),
            N("LIM:LOW", "Low (R)", "Ω", 1e5, 5e10, "Limit"),
            N("LIM:HIGH", "High (R)", "Ω", 1e5, 5e10, "Limit", Off),
            B("RANG:AUTO", "Range auto", "Range"),
            N("RANG:UPP", "Current range", "A", 0, 0.01, "Range", note: "ใช้เมื่อ Range auto = OFF"),
            N("TIME:RAMP", "Ramp", "s", 0.1, 999, "Time", Off),
            N("TIME:DWEL", "Dwell", "s", 0.1, 999, "Time", Off),
            N("TIME:TEST", "Test", "s", 0.3, 999, "Time", Cont),
            N("TIME:FALL", "Fall", "s", 0.1, 999, "Time", Off),
        }.Concat(HiLo()).ToArray(),

        ["DCR"] = new[]
        {
            N("LIM:HIGH", "High", "Ω", 1e-4, 2e6, "Limit"),
            N("LIM:LOW", "Low", "Ω", 1e-4, 2e6, "Limit", Off),
            B("RANG:AUTO", "Range auto", "Range"),
            N("RANG:UPP", "Resistance range", "Ω", 0, 2e6, "Range", note: "ใช้เมื่อ Range auto = OFF"),
            N("TIME:DWEL", "Dwell", "s", 0.1, 999, "Time", Off),
            N("TIME:SWITCH", "Switch time", "s", 0.01, 0.2, "Time", Off, "คำสั่ง SWITCH ต้องพิมพ์เต็ม (ไม่มีรูปย่อ)"),
            N("TIME:TEST", "Test", "s", 0.1, 999, "Time", new[] { "KEY", "OFF" }, "KEY = เทสค้างจนกด START / STOP — DWELL+TEST ≥ 0.4s+Switch"),
        }.Concat(HiLo()).ToArray(),

        ["OSC"] = new[]
        {
            N("LIM:OPEN", "Open", "", null, null, "Limit", note: "% เทียบ Cs"),
            N("LIM:SHOR", "Short", "", null, null, "Limit", Off, "% เทียบ Cs"),
            R("CORR:SAMP", "Sample (range, Cs)", "Sample", "ได้จาก SAMPLE GET หน้า ตั้งค่า"),
        }.Concat(HiLo()).ToArray(),

        ["IWT"] = Impulse(32.9).Concat(new[]
        {
            Pct("DPRAT:LIM:PLUS", "ΔPk% LIMIT+", "Δ"),
            Pct("DPRAT:LIM:MIN", "ΔPk% LIMIT-", "Δ"),
            Pct("DRA:LIM:PLUS", "ΔR.Area LIMIT+", "Δ"),
            Pct("DRA:LIM:MIN", "ΔR.Area LIMIT-", "Δ"),
            Pct("DFREQ:LIM:PLUS", "ΔFreq LIMIT+", "Δ"),
            Pct("DFREQ:LIM:MIN", "ΔFreq LIMIT-", "Δ"),
            R("CORR:SAMP:VAL", "มี Sample waveform", "Sample", "1 = มีแล้ว / เปลี่ยน Voltage, Width ต้องทำ SAMPLE GET ใหม่"),
            R("CORR:OUTP", "Sample output (V)", "Sample"),
        }).Concat(HiLo()).ToArray(),

        ["ICOMPARE"] = Impulse(1.9)
            .Concat(Enumerable.Range(1, 6).Select(n => G(n, "Winding")))
            .Append(R("CORR:SAMP:VAL", "มี Sample waveform", "Sample"))
            .ToArray(),

        ["HSCC"] = Enumerable.Range(1, 40).Select(n => G(n, "Group")).ToArray(),

        ["PA"] = new[]
        {
            T("MESS", "Message", "Pause", 15),
            N("TIME:TEST", "Time", "s", 0.1, 9999, "Pause", new[] { "KEY" }, "KEY = รอกด START ที่เครื่อง"),
        },

        ["LX"] = new[]
        {
            N("LIM:HIGH", "Lx high", "H", -99.999, 99.999, "Limit", Off),
            N("LIM:LOW", "Lx low", "H", -99.999, 99.999, "Limit", Off),
            N("LIM:Q:HIGH", "Q high", "", -99999, 99999, "Limit", Off),
            N("LIM:Q:LOW", "Q low", "", -99999, 99999, "Limit", Off),
        }.Concat(HiLo()).ToArray(),

        ["LBALANCE"] = new[]
        {
            C("TYPE", "Type", "Limit", "ABS", "PERCent"),
            N("LIM:ABS", "Limit (ABS)", "H", null, null, "Limit", Off),
            N("LIM:PERC", "Limit (%)", "", null, null, "Limit", Off),
        }.Concat(Enumerable.Range(1, 32).Select(n => G(n, "Group"))).ToArray(),

        ["YDELTA"] = new[]
        {
            C("TYPE", "Type", "Type", "DELTa", "Y"),
            N("LIM:RAB", "Rab / R1 high", "Ω", 1e-4, 2e6, "Limit"),
            N("LIM:RAB:LOW", "Rab / R1 low", "Ω", 1e-4, 2e6, "Limit", Off),
            N("LIM:RBC", "Rbc / R2 high", "Ω", 1e-4, 2e6, "Limit"),
            N("LIM:RBC:LOW", "Rbc / R2 low", "Ω", 1e-4, 2e6, "Limit", Off),
            N("LIM:RCA", "Rca / R3 high", "Ω", 1e-4, 2e6, "Limit"),
            N("LIM:RCA:LOW", "Rca / R3 low", "Ω", 1e-4, 2e6, "Limit", Off),
            N("LIM:BAL", "Balance", "Ω", 1e-4, 2e6, "Limit", Off),
            B("RANG:AUTO", "Range auto", "Range"),
            N("RANG:UPP", "Resistance range", "Ω", 0, 2e6, "Range"),
            N("TIME:SWITCH", "Switch time", "s", 0.01, 0.2, "Time", Off),
            N("TIME:TEST", "Test (x3)", "s", 0.5, 1, "Time"),
            Ch("CHAN:A", "Point A"), Ch("CHAN:B", "Point B"), Ch("CHAN:C", "Point C"),
        },

        ["ECONNECT"] = new[] { T("MESS", "Message", "Exterior", 15) }.Concat(HiLo()).ToArray(),
    };

    public static IReadOnlyList<ParamDef> For(string? mode) =>
        Map.TryGetValue(Modes.Normalize(mode), out var d) ? d : Array.Empty<ParamDef>();

    /// <summary>ช่องที่ใช้ "สร้าง" step ใหม่ของโหมดนั้น (ทดลอง: คู่มือไม่มีคำสั่งเพิ่ม step ตรง ๆ)</summary>
    public static (string Path, string Value) CreateProbe(string mode) => Modes.Normalize(mode) switch
    {
        "AC" or "DC" or "IR" => ("LEV", "500"),
        "IWT" or "ICOMPARE" => ("LEV", "500"),
        "DCR" => ("LIM:HIGH", "100"),
        "YDELTA" => ("LIM:RAB", "100"),
        "OSC" => ("LIM:OPEN", "50"),
        "PA" => ("TIME:TEST", "1"),
        "LX" => ("LIM:HIGH", "OFF"),
        "LBALANCE" => ("LIM:PERC", "OFF"),
        "HSCC" => ("CHAN:GRO1", "1,2"),
        "ECONNECT" => ("MESS", "\"EXTERIOR\""),
        _ => ("LEV", "500"),
    };
}

/// <summary>การตั้งค่าระบบ (SYSTem:TCONtrol ฯลฯ คู่มือ 4.5 / 7.5.3) — path เต็ม</summary>
public static class SystemParamMap
{
    public static readonly ParamDef[] All =
    {
        new("SYST:TCON:TIME:PASS", "PASS HOLD", ParamKind.Number, "s", 0.2, 99.9, Section: "Test control"),
        new("SYST:TCON:AC:FREQ", "ACV frequency", ParamKind.Number, "Hz", 50, 60, Section: "Test control", Note: "50 หรือ 60"),
        new("SYST:TCON:AGC", "Software AGC", ParamKind.Bool, Section: "Test control"),
        new("SYST:TCON:WRAN", "WV auto range", ParamKind.Bool, Section: "Test control"),
        new("SYST:TCON:GFI", "GFI", ParamKind.Bool, Section: "Test control", Note: "ตัดไฟเมื่อกระแสรั่วผ่านคน > 0.5mA — ควรเปิดไว้"),
        new("SYST:TCON:FAIL:OPER", "AFTER FAIL", ParamKind.Choice, Choices: new[] { "CONTinue", "STOP" }, Section: "Test control"),
        new("SYST:TCON:RJUD", "Ramp judgment", ParamKind.Bool, Section: "Test control"),
        new("SYST:TCON:TRIG", "Trigger delay", ParamKind.Number, "s", 0.01, 9.999, new[] { "OFF" }, Section: "Test control"),
        new("SYST:TCON:DCRB", "DCR balance", ParamKind.Number, "Ω", 1e-4, 2e6, new[] { "OFF" }, Section: "Test control"),
        new("SYST:TCON:IWT:TIME:INT", "IWT interval", ParamKind.Number, "s", 0.05, 0.16, Section: "Test control", Note: "เปลี่ยนแล้วต้อง SAMPLE GET ใหม่"),

        new("SYST:TCON:TEMP", "T. compensation", ParamKind.Choice, Choices: new[] { "OFF", "MANual", "MEASure" }, Section: "Temperature"),
        new("SYST:TCON:TEMP:UNIT", "Unit", ParamKind.Choice, Choices: new[] { "C", "F" }, Section: "Temperature"),
        new("SYST:TCON:TEMP:TCO", "Thermal coeff.", ParamKind.Int, "ppm", 0, 9999, Section: "Temperature"),
        new("SYST:TCON:TEMP:BTEM", "Base temp.", ParamKind.Number, "°", -10, 211.8, Section: "Temperature"),
        new("SYST:TCON:TEMP:ETEM", "Env. temp. (MANUAL)", ParamKind.Number, "°", -10, 211.8, Section: "Temperature"),

        new("SYST:TCON:LX:ECIR", "Ls / Lp", ParamKind.Choice, Choices: new[] { "SERies", "PARallel" }, Section: "L conditions (3252)"),
        new("SYST:TCON:LX:FREQ", "Frequency", ParamKind.Number, "Hz", 20, 1e6, Section: "L conditions (3252)"),
        new("SYST:TCON:LX:LEV", "Level", ParamKind.Number, "V", 0.01, 2, Section: "L conditions (3252)"),
        new("SYST:TCON:LX:RANG:AUTO", "Range auto", ParamKind.Bool, Section: "L conditions (3252)"),
        new("SYST:TCON:LX:RANG", "Range", ParamKind.Choice, Choices: new[] { "1", "3", "5", "7", "8", "10" }, Section: "L conditions (3252)"),
        new("SYST:TCON:LX:SPE", "Speed", ParamKind.Choice, Choices: new[] { "FAST", "MEDium", "SLOW" }, Section: "L conditions (3252)"),
        new("SYST:TCON:LX:TIM", "Timeout", ParamKind.Number, "s", 1, 300, Section: "L conditions (3252)"),

        new("TRIG:SOUR", "Trigger source", ParamKind.Choice, Choices: new[] { "IMMediate", "EXTernal", "MANual" }, Section: "Remote",
            Note: "IMM = เริ่มจากคำสั่งเท่านั้น / EXT = + Handler / MAN = + ปุ่ม START หน้าเครื่อง"),
        new("FUNC", "Function", ParamKind.Choice, Choices: new[] { "GENeral", "BREakdown" }, Section: "Remote", QuotedChoice: true,
            Note: "หน้าเว็บนี้ใช้กับ GENeral (BREakdown = IWT BDV mode)"),
        new("DISP:ENAB", "Display", ParamKind.Bool, Section: "Remote"),

        new("SYST:VERS", "SCPI version", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SYST:LOCK:OWN", "Lock owner", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SYST:OPT:SCAN", "Scan box enabled", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SYST:OPT:SCAN:CHAN:VAL", "Valid channels", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SYST:OPT:LCOM", "L combine (3252)", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SAF:STAR:CORR:OPEN", "OPEN correction", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SAF:STAR:CORR:SHOR", "SHORT correction", ParamKind.ReadOnly, Section: "ข้อมูล"),
        new("SAF:STAR:CORR:SAMP", "SAMPLE (OSC)", ParamKind.ReadOnly, Section: "ข้อมูล"),
    };
}
