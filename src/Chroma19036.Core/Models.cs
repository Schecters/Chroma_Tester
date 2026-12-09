using Chroma19036.Core.Protocol;

namespace Chroma19036.Core;

public sealed record IdnInfo(string Raw, string Maker, string Model, string Serial, string Firmware, double FirmwareNumber)
{
    /// <summary>FW ≥ 3.00 มีคำสั่ง SAF:RES:ALL:STATe? (ไม่รู้ FW = ลองใช้)</summary>
    public bool SupportsState => FirmwareNumber <= 0 || FirmwareNumber >= 3.0;
}

public sealed record MetValue(string Label, string Unit, string Raw);

public sealed record LiveReading(int? Step, string Mode, IReadOnlyList<MetValue> Mets, double? TimeLeft, DateTimeOffset At);

public sealed class StepResult
{
    public int Index { get; set; }
    public string Mode { get; set; } = "";
    public string StateRaw { get; set; } = "";
    public StepOutcome Outcome { get; set; }
    public string Text { get; set; } = "";
    public List<MetValue> Mets { get; set; } = new();
    public double? TestTime { get; set; }
    public List<double>? Waveform { get; set; }
}

public sealed class RunReadout
{
    public bool Completed { get; set; }
    public int Total { get; set; }
    public List<StepResult> Steps { get; set; } = new();
}

public sealed class ParamValueRead
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Section { get; set; } = "";
    public string Unit { get; set; } = "";
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string[]? Tokens { get; set; }
    public string[]? Choices { get; set; }
    public bool Percent { get; set; }
    public string? Note { get; set; }
    public string Raw { get; set; } = "";
    public string Display { get; set; } = "";
    public string Edit { get; set; } = "";
    public string? Error { get; set; }

    public static ParamValueRead From(ParamDef p) => new()
    {
        Path = p.Path,
        Label = p.Label,
        Kind = p.Kind.ToString(),
        Section = p.Section,
        Unit = p.Unit,
        Min = p.Min,
        Max = p.Max,
        Tokens = p.Tokens?.Select(ParamValue.Short).ToArray(),
        Choices = p.Choices,
        Percent = p.Percent,
        Note = p.Note,
    };
}

public sealed class StepDefinition
{
    public int Main { get; set; }
    public int? Sub { get; set; }
    public string Label => Sub is null ? $"{Main}" : $"{Main}.{Sub}";
    public string Mode { get; set; } = "";
    public string ModeLabel => Modes.Label(Mode);
    public int SubCount { get; set; }
    public List<ParamValueRead> Params { get; set; } = new();
}

public sealed class ParamWriteResult
{
    public string Path { get; set; } = "";
    public bool Ok { get; set; }
    public string? Sent { get; set; }
    public string? Error { get; set; }
    public string? Display { get; set; }
}

public sealed record ProgramInfo(int Index, string Name, int? Steps);
