namespace Chroma19036.Core.Protocol;

public enum StepOutcome { Pass, Fail, Aborted, Skip, Incomplete }

public sealed record StateItem(int Code, string Text, bool IsFail);

/// <summary>
/// แปลรหัสผลตัดสิน
///  - SAF:RES:ALL:STATe? (FW ≥ 3.00): รหัส = โหมด×100 + สาเหตุ, หลายสาเหตุคั่น '+' (ตาราง 7-32 / 7-33)
///  - SAF:RES:ALL? (FW เก่า): รหัสเลขต่อโหมด (ตาราง 7-31 / 7-32)
/// </summary>
public static class ResultStateMap
{
    static readonly Dictionary<int, string> General = new()
    {
        [0] = "STANDBY", [1] = "UNCOMPLETED", [2] = "SKIP", [3] = "TESTING", [4] = "ABORT", [5] = "COMPLETED", [6] = "PASS",
    };

    static readonly Dictionary<int, string> Cause = new()
    {
        [1] = "OUTPUT FAIL", [2] = "HIGH FAIL", [3] = "REAL HIGH FAIL", [4] = "LOW FAIL", [5] = "ARC FAIL",
        [6] = "OPEN FAIL", [7] = "SHORT FAIL", [8] = "AREA+ FAIL", [9] = "AREA- FAIL", [10] = "DIF-AREA FAIL",
        [11] = "FLUTTER FAIL", [12] = "LAPLAC FAIL", [31] = "DCR BALANCE FAIL", [32] = "GFI FAIL",
        [33] = "Lx VALUE INVALID", [34] = "Q VALUE INVALID", [35] = "TIMEOUT", [36] = "SAMPLE FAIL",
        [37] = "OUTPUT INVALID", [38] = "CHANNEL INVALID", [39] = "SCANNER MISSING", [40] = "T. PROBE MISSING",
        [41] = "OUTPUT VOLTAGE LIMITED", [51] = "TOTAL TIME TOO SHORT", [52] = "HIGH FAIL (RANGE ERROR)",
        [53] = "HIGH FAIL (TOTAL TIME NOT ENOUGH)", [54] = "SAMPLE FAIL (NOT ENOUGH CYCLES)",
        [55] = "ΔPk%+ FAIL", [56] = "ΔPk%- FAIL", [57] = "ΔR.AREA+ FAIL", [58] = "ΔR.AREA- FAIL",
        [59] = "ΔFREQ+ FAIL", [60] = "ΔFREQ- FAIL",
    };

    static readonly Dictionary<int, string> ModeByHundreds = new()
    {
        [1] = "AC", [2] = "DC", [3] = "IR", [4] = "OSC", [5] = "DCR", [6] = "IWT", [7] = "HSCC", [8] = "PA",
        [9] = "Δ/Y DCR", [10] = "IWT CMP", [11] = "Lx", [12] = "Lx BAL", [13] = "EXT CONN",
    };

    public static StateItem Decode(int code)
    {
        if (code < 100)
        {
            if (General.TryGetValue(code, out var g)) return new StateItem(code, g, false);
            return new StateItem(code, Cause.TryGetValue(code, out var c0) ? c0 : $"CODE {code}", true);
        }
        // รหัสที่มีโหมดนำหน้า (101, 304, 608 ...) = FAIL เสมอ / รหัสทั่วไป 0-6 ไม่มีโหมดนำหน้า (ตาราง 7-32)
        var mode = code / 100;
        var cause = code % 100;
        var text = Cause.TryGetValue(cause, out var c) ? c : $"CODE {code}";
        var prefix = ModeByHundreds.TryGetValue(mode, out var m) ? m + " " : "";
        return new StateItem(code, prefix + text, true);
    }

    /// <summary>แยก "608+612" / "6"</summary>
    public static IReadOnlyList<StateItem> Parse(string? field)
    {
        var list = new List<StateItem>();
        foreach (var part in (field ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Scpi.TryNum(part, out var v) && !Scpi.IsSpecial(v)) list.Add(Decode((int)Math.Round(v)));
        }
        return list;
    }

    public static StepOutcome Outcome(IReadOnlyList<StateItem> items)
    {
        if (items.Count == 0) return StepOutcome.Incomplete;
        if (items.Any(i => i.IsFail)) return StepOutcome.Fail;
        if (items.Any(i => i.Code == 4)) return StepOutcome.Aborted;
        if (items.Any(i => i.Code is 5 or 6)) return StepOutcome.Pass;
        if (items.Any(i => i.Code == 2)) return StepOutcome.Skip;
        return StepOutcome.Incomplete;
    }

    static readonly Dictionary<(string Mode, int Code), string> Legacy = new()
    {
        [("AC", 33)] = "HIGH / OUTPUT FAIL", [("AC", 34)] = "LOW / OPEN FAIL", [("AC", 35)] = "ARC FAIL",
        [("AC", 36)] = "SHORT / GFI FAIL", [("AC", 42)] = "REAL HIGH FAIL",
        [("DC", 49)] = "HIGH / OUTPUT FAIL", [("DC", 50)] = "LOW / OPEN FAIL", [("DC", 51)] = "ARC FAIL",
        [("DC", 52)] = "SHORT / GFI FAIL",
        [("IR", 65)] = "HIGH FAIL", [("IR", 66)] = "LOW / OUTPUT FAIL", [("IR", 68)] = "SHORT / GFI FAIL",
        [("DCR", 17)] = "HIGH FAIL", [("DCR", 18)] = "LOW FAIL",
        [("YDELTA", 17)] = "HIGH FAIL", [("YDELTA", 18)] = "LOW FAIL",
        [("IWT", 81)] = "AREA+ FAIL", [("IWT", 82)] = "AREA- FAIL", [("IWT", 83)] = "DIF-AREA FAIL",
        [("IWT", 84)] = "FLUTTER FAIL", [("IWT", 85)] = "LAPLAC FAIL",
        [("ICOMPARE", 81)] = "AREA+ FAIL", [("ICOMPARE", 82)] = "AREA- FAIL", [("ICOMPARE", 83)] = "DIF-AREA FAIL",
        [("ICOMPARE", 84)] = "FLUTTER FAIL", [("ICOMPARE", 85)] = "LAPLAC FAIL",
        [("HSCC", 18)] = "OPEN FAIL",
        [("OSC", 97)] = "SHORT FAIL", [("OSC", 98)] = "OPEN FAIL",
        [("LX", 17)] = "HIGH FAIL", [("LX", 18)] = "LOW FAIL",
        [("LBALANCE", 17)] = "HIGH FAIL",
    };

    /// <summary>รหัสจาก SAF:RES:ALL? (FW เก่าที่ไม่มี :STATe?)</summary>
    public static (StepOutcome Outcome, string Text) DecodeLegacy(string mode, string? raw)
    {
        if (!Scpi.TryNum(raw, out var v)) return (StepOutcome.Incomplete, raw ?? "");
        var code = (int)Math.Round(v);
        return code switch
        {
            112 => (StepOutcome.Incomplete, "STANDBY / UNCOMPLETED"),
            113 => (StepOutcome.Aborted, "ABORT"),
            114 => (StepOutcome.Fail, "SETTING ERROR (SAMPLE / OUTPUT / CHANNEL / SCANNER / T.PROBE)"),
            115 => (StepOutcome.Incomplete, "TESTING"),
            116 => (StepOutcome.Pass, "PASS"),
            _ => (StepOutcome.Fail,
                Legacy.TryGetValue((Modes.Normalize(mode), code), out var t) ? t : $"FAIL (code {code})"),
        };
    }
}
