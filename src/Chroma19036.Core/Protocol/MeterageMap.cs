namespace Chroma19036.Core.Protocol;

public sealed record MetDef(string Label, string Unit);

/// <summary>ความหมายของ METerage1~8 ในแต่ละโหมด (คู่มือ ตาราง 7-30 / 7-31)</summary>
public static class MeterageMap
{
    static readonly Dictionary<string, MetDef[]> Map = new()
    {
        ["AC"] = new MetDef[] { new("Voltage", "V"), new("Current", "A"), new("HFCC", "F"), new("Real current", "A") },
        ["DC"] = new MetDef[] { new("Voltage", "V"), new("Current", "A"), new("HFCC", "F") },
        ["IR"] = new MetDef[] { new("Voltage", "V"), new("Resistance", "Ω") },
        ["DCR"] = new MetDef[] { new("Resistance", "Ω"), new("Temperature", "°"), new("Real resistance", "Ω") },
        ["IWT"] = new MetDef[]
        {
            new("Output", "V"), new("Area", ""), new("Dif-Area", ""), new("Flutter", ""), new("Laplac", ""),
            new("ΔPk%", ""), new("ΔR.Area", ""), new("ΔFreq", ""),
        },
        ["ICOMPARE"] = new MetDef[] { new("Output", "V"), new("Area", ""), new("Dif-Area", ""), new("Flutter", ""), new("Laplac", "") },
        ["YDELTA"] = new MetDef[] { new("Rab", "Ω"), new("Rbc", "Ω"), new("Rca", "Ω"), new("Temperature", "°") },
        ["HSCC"] = new MetDef[] { new("Fail group", "") },
        ["OSC"] = new MetDef[] { new("Output", "V"), new("Capacitance", "F") },
        ["PA"] = Array.Empty<MetDef>(),
        ["LX"] = new MetDef[] { new("Lx", "H"), new("Q", "") },
        ["LBALANCE"] = new MetDef[] { new("Fail group", ""), new("Percent", ""), new("ABS", "H") },
        ["ECONNECT"] = Array.Empty<MetDef>(),
    };

    public static IReadOnlyList<MetDef> For(string? mode) =>
        Map.TryGetValue(Modes.Normalize(mode), out var d) ? d : Array.Empty<MetDef>();
}
