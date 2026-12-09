using Chroma19036.Core.Protocol;

namespace Chroma19036.Core.Runtime;

/// <summary>สรุปผลรอบเทสเป็นค่าที่ PLC / server ใช้</summary>
public static class RunSummary
{
    /// <summary>PASS | FAIL | ABORT | ERROR</summary>
    public static string ResultText(string result) => result switch
    {
        "Pass" => "PASS",
        "Fail" => "FAIL",
        "Aborted" => "ABORT",
        _ => "ERROR",
    };

    /// <summary>รหัสผลที่เขียนให้ PLC: 1 PASS · 2 FAIL · 3 ABORT · 4 ERROR</summary>
    public static int PlcResult(string result) => result switch
    {
        "Pass" => 1,
        "Fail" => 2,
        "Aborted" => 3,
        _ => 4,
    };

    /// <summary>step แรกที่ FAIL + รหัสแรกของ step นั้น (เช่น 304) + ข้อความ — ไม่มี = (0, 0, null)</summary>
    public static (int Step, int Code, string? Text) FirstFail(IReadOnlyList<StepResult> steps)
    {
        var s = steps.FirstOrDefault(x => x.Outcome == StepOutcome.Fail);
        if (s == null) return (0, 0, null);
        var items = ResultStateMap.Parse(s.StateRaw);
        var code = items.FirstOrDefault(i => i.IsFail)?.Code ?? items.FirstOrDefault()?.Code ?? 0;
        return (s.Index, code, s.Text);
    }
}
