namespace Chroma19036.Core.Protocol;

/// <summary>โหมดของ step (คู่มือ 4.7.2) และชื่อ node ใน SCPI</summary>
public static class Modes
{
    public static readonly string[] All =
        { "AC", "DC", "IR", "DCR", "IWT", "YDELTA", "ICOMPARE", "HSCC", "OSC", "PA", "LX", "LBALANCE", "ECONNECT" };

    public static string Normalize(string? mode)
    {
        var u = (mode ?? "").Trim().Trim('"').ToUpperInvariant();
        if (u.StartsWith("YDEL")) return "YDELTA";
        if (u.StartsWith("ICOM")) return "ICOMPARE";
        if (u.StartsWith("LBAL")) return "LBALANCE";
        if (u.StartsWith("ECON")) return "ECONNECT";
        return u;
    }

    /// <summary>node ที่ใช้ใน SAF:STEP&lt;n&gt;:&lt;node&gt;:...</summary>
    public static string Node(string mode) => Normalize(mode) switch
    {
        "YDELTA" => "YDEL",
        "ICOMPARE" => "ICOM",
        "LBALANCE" => "LBAL",
        "ECONNECT" => "ECON",
        var x => x,
    };

    public static string Label(string mode) => Normalize(mode) switch
    {
        "AC" => "AC Withstand",
        "DC" => "DC Withstand",
        "IR" => "Insulation Resistance",
        "DCR" => "DC Resistance",
        "IWT" => "Impulse Winding",
        "YDELTA" => "Δ/Y DCR",
        "ICOMPARE" => "IWT Compare",
        "HSCC" => "High Speed Contact Check",
        "OSC" => "Open/Short Check",
        "PA" => "Pause",
        "LX" => "Inductance (Lx)",
        "LBALANCE" => "Lx Balance",
        "ECONNECT" => "Exterior Connect",
        var x => x,
    };

    /// <summary>โหมดที่จ่ายไฟแรงสูง (AC / DC / IR / IWT)</summary>
    public static bool IsHighVoltage(string mode) => Normalize(mode) is "AC" or "DC" or "IR" or "IWT" or "ICOMPARE";
}
