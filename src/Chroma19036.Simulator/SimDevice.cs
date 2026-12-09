using System.Globalization;
using System.Text.RegularExpressions;
using Chroma19036.Core.Protocol;

namespace Chroma19036.Simulator;

public sealed class SimStep
{
    public string Mode { get; set; } = "AC";
    public Dictionary<string, string> Params { get; } = new(StringComparer.OrdinalIgnoreCase);

    public SimStep Clone()
    {
        var s = new SimStep { Mode = Mode };
        foreach (var kv in Params) s.Params[kv.Key] = kv.Value;
        return s;
    }
}

/// <summary>
/// เครื่อง 19036 จำลอง: ตอบ SCPI ตามคู่มือ (บางส่วน) ใช้พัฒนา / ทดสอบโดยไม่ต้องต่อเครื่องจริง
/// เทส 1 step ใช้เวลา StepSeconds วินาที
/// </summary>
public sealed class SimDevice
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly object gate = new();
    readonly Random rnd = new();

    public string Firmware { get; set; } = "3.02";
    public string Scenario { get; set; } = "PassAll";
    public double StepSeconds { get; set; } = 2;

    List<SimStep> steps = new();
    readonly Dictionary<int, (string Name, List<SimStep> Steps)> memories = new();
    readonly Queue<string> errors = new();
    readonly Dictionary<string, string> settings = new(StringComparer.OrdinalIgnoreCase);
    string func = "GENERAL";

    // รอบเทส
    bool running;
    DateTime runStart;
    double runDuration;
    string runKind = "TEST";
    int failIndex = -1;
    readonly List<(int Code, int Legacy, string[] Mets, double Time)> results = new();
    bool completed;
    int total;

    public SimDevice()
    {
        var ac = new SimStep { Mode = "AC" };
        ac.Params["LEV"] = "1500"; ac.Params["LIM:HIGH"] = "0.003"; ac.Params["TIME:TEST"] = "3";
        var ir = new SimStep { Mode = "IR" };
        ir.Params["LEV"] = "500"; ir.Params["LIM:LOW"] = "100000000"; ir.Params["TIME:TEST"] = "2";
        var dcr = new SimStep { Mode = "DCR" };
        dcr.Params["LIM:HIGH"] = "100"; dcr.Params["LIM:LOW"] = "1"; dcr.Params["TIME:TEST"] = "0.5";
        var iwt = new SimStep { Mode = "IWT" };
        iwt.Params["LEV"] = "1000"; iwt.Params["WIDT"] = "6"; iwt.Params["PULS"] = "1"; iwt.Params["CORR:SAMP:VAL"] = "1";
        steps = new List<SimStep> { ac, ir, dcr, iwt };
        memories[1] = ("DEMO-4STEP", steps.Select(s => s.Clone()).ToList());
        memories[2] = ("AC-ONLY", new List<SimStep> { ac.Clone() });
        settings["SYST:TCON:FAIL:OPER"] = "STOP";
        settings["TRIG:SOUR"] = "MAN";
        settings["SYST:TCON:GFI"] = "1";
        settings["SYST:TCON:AGC"] = "1";
        settings["SYST:TCON:TIME:PASS"] = "0.5";
        settings["SYST:TCON:AC:FREQ"] = "60";
    }

    // ---------------- normalize SCPI header ----------------

    static readonly Dictionary<string, string> Exceptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DPRATIO"] = "DPRAT", ["DPRAT"] = "DPRAT", ["DRAREA"] = "DRA", ["DRA"] = "DRA",
        ["DFREQUENCY"] = "DFREQ", ["DFREQ"] = "DFREQ", ["SWITCH"] = "SWITCH",
        ["ICOMPARE"] = "ICOM", ["YDELTA"] = "YDEL", ["LBALANCE"] = "LBAL", ["ECONNECT"] = "ECON",
        ["GROUP"] = "GRO", ["SNUMBER"] = "SNUM", ["NSTATES"] = "NST",
    };

    static readonly Regex TokenRe = new(@"^([A-Z*]+?)(\d*)$", RegexOptions.Compiled);

    static string ShortWord(string w)
    {
        if (Exceptions.TryGetValue(w, out var e)) return e;
        if (w.Length <= 4 || w.StartsWith('*')) return w;
        var four = w[..4];
        return "AEIOU".Contains(four[3]) ? w[..3] : four;
    }

    public static string NormalizeHeader(string header)
    {
        var h = header.Trim().TrimStart(':').ToUpperInvariant();
        var query = h.EndsWith('?');
        if (query) h = h[..^1];
        var parts = h.Split(':', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var m = TokenRe.Match(p);
            return m.Success ? ShortWord(m.Groups[1].Value) + m.Groups[2].Value : p;
        }).ToList();
        if (parts.Count > 0 && parts[0] == "SOUR") parts.RemoveAt(0);
        // ตัด node ที่ไม่บังคับ ([:MAIN], [:SEQuence], [:ONCE], [:NEXT], [:ELAPsed], [:JUDGment] ...)
        var s = string.Join(":", parts);
        s = s.Replace(":ELAP", "").Replace(":MAIN:", ":").Replace("TRIG:SEQ:", "TRIG:").Replace("SYST:ERR:NEXT", "SYST:ERR")
             .Replace(":ONCE", "").Replace("SAF:SNUM:TOT", "SAF:SNUM").Replace("SAF:RES:LAST:", "SAF:RES:")
             .Replace("SYST:TCON:TEMP:COMP:ENAB", "SYST:TCON:TEMP").Replace("SYST:TCON:TEMP:COMP", "SYST:TCON:TEMP")
             .Replace("SAF:RES:TOT:JUDG", "SAF:RES:TOT").Replace("SAF:RES:ALL:JUDG", "SAF:RES:ALL");
        if (s.EndsWith(":MAIN")) s = s[..^5];
        return query ? s + "?" : s;
    }

    /// <summary>แยกหลายคำสั่งในบรรทัดเดียว (คั่น ;) โดยไม่ตัดใน "..."</summary>
    public static List<string> SplitCommands(string line)
    {
        var list = new List<string>();
        var inQ = false;
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQ = !inQ;
            else if (line[i] == ';' && !inQ)
            {
                list.Add(line[start..i]);
                start = i + 1;
            }
        }
        list.Add(line[start..]);
        return list.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    }

    // ---------------- run progression ----------------

    void Update()
    {
        if (!running) return;
        var elapsed = (DateTime.Now - runStart).TotalSeconds;
        if (runKind != "TEST")
        {
            if (elapsed >= runDuration) running = false;
            return;
        }
        var stop = settings.TryGetValue("SYST:TCON:FAIL:OPER", out var fo) && fo.StartsWith("STOP", StringComparison.OrdinalIgnoreCase);
        while (results.Count < steps.Count && elapsed >= (results.Count + 1) * StepSeconds)
        {
            var i = results.Count;
            var fail = i == failIndex;
            results.Add(MakeResult(steps[i], fail));
            if (fail && stop)
            {
                for (var j = i + 1; j < steps.Count; j++) results.Add((1, 112, Array.Empty<string>(), 0));
                running = false;
                completed = false;
                total = -1;
                return;
            }
        }
        if (results.Count >= steps.Count)
        {
            running = false;
            completed = true;
            total = results.Any(r => r.Code != 6) ? -1 : 1;
        }
    }

    static int ModeBase(string mode) => Modes.Normalize(mode) switch
    {
        "AC" => 100, "DC" => 200, "IR" => 300, "OSC" => 400, "DCR" => 500, "IWT" => 600, "HSCC" => 700, "PA" => 800,
        "YDELTA" => 900, "ICOMPARE" => 1000, "LX" => 1100, "LBALANCE" => 1200, "ECONNECT" => 1300, _ => 0,
    };

    string P(SimStep s, string key, string def) => s.Params.TryGetValue(key, out var v) ? v : def;

    (int Code, int Legacy, string[] Mets, double Time) MakeResult(SimStep s, bool fail)
    {
        var mode = Modes.Normalize(s.Mode);
        string N(double v) => v.ToString("E6", Inv);
        var lev = double.TryParse(P(s, "LEV", "0"), NumberStyles.Float, Inv, out var l) ? l : 0;
        string[] mets = mode switch
        {
            "AC" => new[] { N(lev), N(fail ? 0.0052 : 0.0012 + rnd.NextDouble() * 0.0003), "+9.910000E+37", "+9.910000E+37", "+9.910000E+37" },
            "DC" => new[] { N(lev), N(fail ? 0.0003 : 0.00002), "+9.910000E+37", "+9.910000E+37", "+9.910000E+37" },
            "IR" => new[] { N(lev), N(fail ? 2.5e6 : 5.1e9 + rnd.NextDouble() * 1e8), "+9.910000E+37", "+9.910000E+37", "+9.910000E+37" },
            "DCR" => new[] { N(fail ? 152.3 : 50.2 + rnd.NextDouble()), "+9.910000E+37", N(50.2), "+9.910000E+37", "+9.910000E+37" },
            "IWT" => new[] { N(lev), N(fail ? 0.15 : 0.012), N(0.008), "120", fail ? "85" : "10", N(0.01), N(0.02), N(0.005) },
            "OSC" => new[] { N(50), N(1.2e-9), "+9.910000E+37", "+9.910000E+37", "+9.910000E+37" },
            _ => new[] { "0", "0", "0", "0", "0" },
        };
        var code = fail ? ModeBase(mode) + (mode switch { "IR" => 4, "IWT" => 8, "OSC" => 6, _ => 2 }) : 6;
        var legacy = !fail ? 116 : mode switch { "AC" => 33, "DC" => 49, "IR" => 66, "IWT" => 81, "OSC" => 98, _ => 17 };
        return (code, legacy, mets, StepSeconds);
    }

    void BeginRun(string kind, double seconds)
    {
        results.Clear();
        completed = false;
        total = 0;
        runKind = kind;
        runDuration = seconds;
        runStart = DateTime.Now;
        running = true;
        failIndex = -1;
        if (kind != "TEST") return;
        if (Scenario.StartsWith("FailStep", StringComparison.OrdinalIgnoreCase) && int.TryParse(Scenario[8..], out var fs))
            failIndex = fs - 1;
        else if (Scenario.Equals("Random", StringComparison.OrdinalIgnoreCase) && rnd.NextDouble() < 0.3)
            failIndex = rnd.Next(steps.Count);
    }

    void Abort()
    {
        if (!running) return;
        running = false;
        if (runKind != "TEST") return;
        var i = results.Count;
        if (i < steps.Count) results.Add((4, 113, Array.Empty<string>(), 0));
        for (var j = i + 1; j < steps.Count; j++) results.Add((1, 112, Array.Empty<string>(), 0));
        completed = false;
        total = 0;
    }

    // ---------------- command handling ----------------

    void Err(int code, string msg)
    {
        ErrorsRaised++;
        if (errors.Count >= 10) return;
        errors.Enqueue($"{code},\"{msg}\"");
    }

    /// <summary>นับ error ที่เกิดทั้งหมด (FakeChromaServer ใช้หยุดประมวลผลบรรทัดเมื่อเกิด error เหมือนเครื่องจริง)</summary>
    public int ErrorsRaised { get; private set; }

    /// <summary>
    /// FW 3.01 (เครื่องจริง SN 190360000918) ไม่มีคำสั่งเหล่านี้ → -113 "Undefined header" และเครื่องเงียบ
    /// DCR TIME:SWITCH, IWT ΔPk% / ΔR.Area / ΔFreq
    /// </summary>
    static bool MissingOnFw301(string path) =>
        path is "TIME:SWITCH" || path.StartsWith("DPRAT:", StringComparison.Ordinal) ||
        path.StartsWith("DRA:", StringComparison.Ordinal) || path.StartsWith("DFREQ:", StringComparison.Ordinal);

    /// <summary>ประมวลผล 1 คำสั่ง คืนคำตอบ (null = ไม่มีคำตอบ)</summary>
    public string? Execute(string command)
    {
        lock (gate)
        {
            Update();
            var sp = command.IndexOf(' ');
            var header = NormalizeHeader(sp >= 0 ? command[..sp] : command);
            var arg = sp >= 0 ? command[(sp + 1)..].Trim() : "";
            var q = header.EndsWith('?');
            try
            {
                return Handle(header, arg, q);
            }
            catch (Exception e)
            {
                Err(-200, "Execution error " + e.Message);
                return null;
            }
        }
    }

    static readonly Regex StepRe = new(@"^SAF:STEP(\d+)(?::SUB(\d+))?(?::(.+))?$", RegexOptions.Compiled);
    static readonly Regex ResMetRe = new(@"^SAF:RES:ALL:MET(\d)\?$", RegexOptions.Compiled);
    static readonly Regex ResWavRe = new(@"^SAF:RES:STEP(\d+):IWT:WAV:VOLT\?$", RegexOptions.Compiled);

    string? Handle(string h, string arg, bool q)
    {
        switch (h)
        {
            case "*IDN?": return $"Chroma ATE,19036,SIM0001,{Firmware}";
            // ---- คำสั่งของเครื่องจำลองเท่านั้น (ทดสอบอัตโนมัติ) ----
            case "SIM:SCEN": Scenario = Scpi.Unquote(arg); return null;
            case "SIM:SCEN?": return Scenario;
            case "SIM:STEP:TIME": if (double.TryParse(arg, NumberStyles.Float, Inv, out var simStep)) StepSeconds = simStep; return null;
            case "*OPC?": return "1";
            case "*CLS": errors.Clear(); return null;
            case "*RST": Abort(); return null;
            case "*RCL":
                if (int.TryParse(arg, out var rcl) && memories.TryGetValue(rcl, out var mem)) steps = mem.Steps.Select(s => s.Clone()).ToList();
                else Err(-222, "Data out of range");
                return null;
            case "*SAV":
                if (int.TryParse(arg, out var sav) && sav is >= 1 and <= 200)
                    memories[sav] = (memories.TryGetValue(sav, out var old) ? old.Name : $"MEM{sav:000}", steps.Select(s => s.Clone()).ToList());
                else Err(-222, "Data out of range");
                return null;
            case "SYST:ERR?": return errors.Count > 0 ? errors.Dequeue() : "+0,\"No error\"";
            case "SYST:VERS?": return "1999.0";
            case "SYST:LOCK:OWN?": return "REMOTE";
            case "SYST:OPT:SCAN?": return "0";
            case "SYST:OPT:SCAN:CHAN:VAL?": return "1:10";
            case "SYST:OPT:LCOM?": return "0";
            case "SYST:KLOC":
            case "SYST:LOCK:REL":
            case "SYST:LOCK:REQ?":
                Err(-113, "Undefined header");
                return null;
            case "FUNC?": return $"\"{func}\"";
            case "FUNC": func = Scpi.Unquote(arg).ToUpperInvariant().StartsWith("BRE") ? "BREAKDOWN" : "GENERAL"; return null;
            case "SAF:STAR":
                if (running) { Err(-221, "Settings conflict"); return null; }
                if (steps.Count == 0) { Err(-221, "Settings conflict"); return null; }
                if (func != "GENERAL") { BeginRun("BDV", 3); return null; }
                BeginRun("TEST", 0);
                return null;
            case "SAF:STOP": Abort(); return null;
            case "SAF:STAT?": return running ? "RUNNING" : "STOPPED";
            case "SAF:FETC?": return Fetch(arg);
            case "SAF:RES:COMP?": return completed ? "1" : "0";
            case "SAF:RES:TOT?": return total.ToString(Inv);
            case "SAF:RES:ALL:MODE?":
                if (results.Count == 0 && !running) return "";
                return string.Join(",", steps.Select(s => Modes.Normalize(s.Mode) switch
                {
                    "YDELTA" => "YDELta", "ICOMPARE" => "ICOMpare", "LBALANCE" => "LBALance", "ECONNECT" => "ECONnect", var x => x,
                }));
            case "SAF:RES:ALL:STAT?":
                if (string.Compare(Firmware, "3", StringComparison.Ordinal) < 0) { Err(-113, "Undefined header"); return null; }
                return string.Join(",", ResultsPadded().Select(r => r.Code.ToString(Inv)));
            case "SAF:RES:ALL?": return string.Join(",", ResultsPadded().Select(r => r.Legacy.ToString(Inv)));
            case "SAF:RES:ALL:TIME:TEST?": return string.Join(",", ResultsPadded().Select(r => r.Time.ToString("E6", Inv)));
            case "SAF:SNUM?":
            case "SAF:SNUM:MAIN?":
                return steps.Count.ToString(Inv);
            case "SAF:STAR:CORR:OPEN":
            case "SAF:STAR:CORR:SHOR":
            case "SAF:STAR:CORR:SAMP":
                if (arg.StartsWith("GET", StringComparison.OrdinalIgnoreCase)) { BeginRun("CORR", 1.5); settings[h] = "1"; }
                else settings[h] = "0";
                return null;
            case "SAF:STAR:CORR:OPEN?":
            case "SAF:STAR:CORR:SHOR?":
            case "SAF:STAR:CORR:SAMP?":
                return settings.TryGetValue(h[..^1], out var cv) ? cv : "0";
            case "MEM:NST?": return "201";
            case "MEM:STAT:DEF:NAME?":
                return int.TryParse(arg, out var mi) && memories.TryGetValue(mi, out var mn) ? $"\"{mn.Name}\"" : "\"\"";
            case "MEM:STAT:SNUM?":
                return int.TryParse(arg, out var ms) && memories.TryGetValue(ms, out var mm) ? mm.Steps.Count.ToString(Inv) : "0";
            case "MEM:STAT:DEF":
            {
                var comma = arg.LastIndexOf(',');
                if (comma > 0 && int.TryParse(arg[(comma + 1)..], out var di) && memories.TryGetValue(di, out var dm))
                    memories[di] = (Scpi.Unquote(arg[..comma]), dm.Steps);
                else Err(-222, "Data out of range");
                return null;
            }
            case "MEM:DEL:LOC":
                if (int.TryParse(arg, out var dl)) memories.Remove(dl);
                return null;
        }

        var wav = ResWavRe.Match(h);
        if (wav.Success) return Waveform();

        var met = ResMetRe.Match(h);
        if (met.Success)
        {
            var mi2 = int.Parse(met.Groups[1].Value) - 1;
            return string.Join(",", ResultsPadded().Select(r => r.Mets.ElementAtOrDefault(mi2) ?? "+9.910000E+37"));
        }

        var st = StepRe.Match(h.TrimEnd('?'));
        if (st.Success) return HandleStep(int.Parse(st.Groups[1].Value), st.Groups[2].Success ? int.Parse(st.Groups[2].Value) : null, st.Groups[3].Value, arg, q);

        if (h.StartsWith("SYST:TCON") || h.StartsWith("TRIG:SOUR") || h.StartsWith("DISP:ENAB"))
        {
            var key = h.TrimEnd('?');
            if (q) return settings.TryGetValue(key, out var v) ? v : "0";
            settings[key] = arg;
            return null;
        }

        Err(-113, "Undefined header");
        return null;
    }

    IEnumerable<(int Code, int Legacy, string[] Mets, double Time)> ResultsPadded()
    {
        if (results.Count == 0 && !running) yield break;
        for (var i = 0; i < steps.Count; i++)
            yield return i < results.Count ? results[i] : (running && i == results.Count ? (3, 115, Array.Empty<string>(), 0) : (1, 112, Array.Empty<string>(), 0));
    }

    string Fetch(string arg)
    {
        var items = arg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var elapsed = running ? (DateTime.Now - runStart).TotalSeconds : 0;
        var idx = Math.Min(steps.Count - 1, (int)(elapsed / StepSeconds));
        var s = steps.Count > 0 ? steps[Math.Max(0, idx)] : new SimStep();
        var stepElapsed = elapsed - idx * StepSeconds;
        var lev = double.TryParse(P(s, "LEV", "0"), NumberStyles.Float, Inv, out var l) ? l : 0;
        var mode = Modes.Normalize(s.Mode);
        double m1 = mode switch { "DCR" => 50 + rnd.NextDouble(), _ => lev * Math.Min(1, stepElapsed / 0.4) };
        double m2 = mode switch { "AC" => 0.0012 + rnd.NextDouble() * 0.0002, "DC" => 2e-5, "IR" => 4e9 + rnd.NextDouble() * 1e9, _ => 0 };
        return string.Join(",", items.Select(it => NormalizeHeader(it) switch
        {
            "STEP" => (running ? idx + 1 : 0).ToString(Inv),
            "MODE" => mode,
            "MET1" => running ? m1.ToString("E6", Inv) : "0",
            "MET2" => running ? m2.ToString("E6", Inv) : "0",
            "TLE" => (running ? Math.Max(0, StepSeconds - stepElapsed) : 0).ToString("0.0", Inv),
            "TEL" => stepElapsed.ToString("0.0", Inv),
            _ => "+9.910000E+37",
        }));
    }

    /// <summary>waveform จำลอง: Sample = jitter 0 / ผลเทส = เพี้ยนจาก Sample เล็กน้อย</summary>
    string Waveform(double jitter = 0.04)
    {
        var pts = new string[512];
        var k = 1 + (rnd.NextDouble() - 0.5) * jitter;
        for (var i = 0; i < 512; i++)
        {
            double v = i < 120 ? 1000 * Math.Cos(i / 120.0 * Math.PI / 2 * 2)
                : 800 * k * Math.Exp(-(i - 120) / (160.0 * k)) * Math.Cos((i - 120) / (9.0 * k));
            pts[i] = v.ToString("E6", Inv);
        }
        return string.Join(",", pts);
    }

    string? HandleStep(int n, int? sub, string rest, string arg, bool q)
    {
        if (sub != null)
        {
            if (rest == "MODE") return null;
            Err(-114, "Header suffix out of range");
            return null;
        }
        if (rest == "SNUM") return q ? "0" : null;
        if (rest == "DEL")
        {
            if (n >= 1 && n <= steps.Count) steps.RemoveAt(n - 1);
            else Err(-222, "Data out of range");
            return null;
        }
        if (rest == "MODE")
        {
            if (n < 1 || n > steps.Count) { Err(-222, "Data out of range"); return null; }
            return Modes.Normalize(steps[n - 1].Mode) switch
            {
                "YDELTA" => "YDELta", "ICOMPARE" => "ICOMpare", "LBALANCE" => "LBALance", "ECONNECT" => "ECONnect", var x => x,
            };
        }
        var colon = rest.IndexOf(':');
        if (colon < 0) { Err(-113, "Undefined header"); return null; }
        var node = rest[..colon];
        var path = rest[(colon + 1)..];
        var mode = Modes.All.FirstOrDefault(m => Modes.Node(m) == node);
        if (mode == null) { Err(-113, "Undefined header"); return null; }
        if (Firmware.StartsWith("3.01", StringComparison.Ordinal) && MissingOnFw301(path)) { Err(-113, "Undefined header"); return null; }

        if (path.EndsWith("CORR:SAMP") && !q && arg.StartsWith("GET", StringComparison.OrdinalIgnoreCase))
        {
            if (n >= 1 && n <= steps.Count) steps[n - 1].Params["CORR:SAMP:VAL"] = "1";
            BeginRun("SAMPLE", 1.5);
            return null;
        }

        if (q && path == "CORR:SAMP:VOLT")
        {
            if (n < 1 || n > steps.Count) { Err(-222, "Data out of range"); return null; }
            return steps[n - 1].Params.TryGetValue("CORR:SAMP:VAL", out var has) && has == "1" ? Waveform(0) : "";
        }

        if (q)
        {
            if (n < 1 || n > steps.Count) { Err(-222, "Data out of range"); return null; }
            var s = steps[n - 1];
            if (Modes.Normalize(s.Mode) != mode) { Err(-221, "Settings conflict"); return null; }
            if (s.Params.TryGetValue(path, out var v)) return v;
            return DefaultValue(mode, path, n);
        }

        if (n == steps.Count + 1) steps.Add(new SimStep { Mode = mode });
        if (n < 1 || n > steps.Count) { Err(-222, "Data out of range"); return null; }
        var step = steps[n - 1];
        if (Modes.Normalize(step.Mode) != mode)
        {
            step.Mode = mode;
            step.Params.Clear();
        }
        var def = StepParamMap.For(mode).FirstOrDefault(d => NormalizeHeader(d.Path) == path);
        if (def == null && !path.StartsWith("CORR")) { Err(-113, "Undefined header"); return null; }
        var value = arg;
        if (def != null && def.Kind is ParamKind.Number or ParamKind.Int)
        {
            if (arg.StartsWith("OFF", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("CONT", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("KEY", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("DEF", StringComparison.OrdinalIgnoreCase))
                value = "+9.910000E+37";
            else if (!Scpi.TryNum(arg, out var num)) { Err(-104, "Data type error"); return null; }
            else if ((def.Min is { } mn && num < mn) || (def.Max is { } mx && num > mx)) { Err(-222, "Data out of range"); return null; }
            else value = num.ToString("E6", Inv);
        }
        else if (def != null && def.Kind == ParamKind.Bool) value = arg.ToUpperInvariant() is "ON" or "1" ? "1" : "0";
        else if (def != null && def.Kind == ParamKind.Group)
        {
            var gn = Regex.Match(path, @"GRO(\d+)").Groups[1].Value;
            value = $"{gn},{arg}";
        }
        step.Params[path] = value;
        if (mode is "IWT" or "ICOMPARE" && path is "LEV" or "WIDT") step.Params["CORR:SAMP:VAL"] = "0";
        return null;
    }

    static string DefaultValue(string mode, string path, int n)
    {
        var def = StepParamMap.For(mode).FirstOrDefault(d => NormalizeHeader(d.Path) == path);
        if (def == null) return path.EndsWith("VAL") ? "0" : "0";
        return def.Kind switch
        {
            ParamKind.Number or ParamKind.Int => def.Tokens is { Length: > 0 } ? "+9.910000E+37" : (def.Min ?? 0).ToString("E6", Inv),
            ParamKind.Bool => "1",
            ParamKind.Choice => ParamValue.Short(def.Choices![0]),
            ParamKind.Text => "\"\"",
            ParamKind.Channel => path.EndsWith("HIGH") ? "(@1(1))" : "(@1(2))",
            ParamKind.Group => Regex.Match(path, @"GRO(\d+)").Groups[1].Value + ",0,0",
            _ => "0",
        };
    }

    public bool IsRunning
    {
        get { lock (gate) { Update(); return running; } }
    }
}
