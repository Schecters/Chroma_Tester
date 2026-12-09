using System.Globalization;
using System.Text.RegularExpressions;

namespace Chroma19036.Core.Protocol;

public sealed record ScpiError(int Code, string Message)
{
    public override string ToString() => $"{Code},\"{Message}\"";
}

/// <summary>ตัวช่วยแปลงค่าที่รับ / ส่งกับเครื่อง (คู่มือ 7.5.1)</summary>
public static class Scpi
{
    /// <summary>+9.900000E+37 = INF</summary>
    public const double InfValue = 9.9e37;
    /// <summary>+9.910000E+37 = NaN / ตั้งเป็น OFF</summary>
    public const double OffValue = 9.91e37;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string[] SplitList(string? s) =>
        string.IsNullOrWhiteSpace(s) ? Array.Empty<string>() : s.Split(',', StringSplitOptions.TrimEntries);

    public static bool TryNum(string? s, out double v) =>
        double.TryParse((s ?? "").Trim().Trim('"'), NumberStyles.Float, Inv, out v);

    /// <summary>ค่าตัวเลขจริง (INF / OFF / แปลงไม่ได้ = null)</summary>
    public static double? Num(string? s) => TryNum(s, out var v) && !IsSpecial(v) ? v : null;

    public static int? Int(string? s) => TryNum(s, out var v) && !IsSpecial(v) ? (int)Math.Round(v) : null;

    public static bool IsSpecial(double v) => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) >= 9.8e37;
    public static bool IsOff(string? s) => TryNum(s, out var v) && Math.Abs(v - OffValue) < 5e34;
    public static bool IsInf(string? s) => TryNum(s, out var v) && Math.Abs(v - InfValue) < 5e34;

    public static string Unquote(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;
    }

    public static string Quote(string s) => "\"" + s.Replace("\"", "") + "\"";

    /// <summary>ตัวเลขสำหรับส่งให้เครื่อง (ไม่ใช้ culture ของเครื่อง)</summary>
    public static string Fmt(double v) => v.ToString("G9", Inv);

    /// <summary>แยกคำตอบ SYST:ERR? เช่น -113,"Undefined header" / +0,"No error"</summary>
    public static ScpiError ParseError(string? s)
    {
        s = (s ?? "").Trim();
        var comma = s.IndexOf(',');
        var codePart = comma >= 0 ? s[..comma] : s;
        var msg = comma >= 0 ? Unquote(s[(comma + 1)..]) : "";
        return int.TryParse(codePart.Trim(), NumberStyles.AllowLeadingSign, Inv, out var code)
            ? new ScpiError(code, msg)
            : new ScpiError(-1, "อ่าน error ไม่ออก: " + s);
    }

    static readonly Regex EngRe = new(
        @"^\s*([-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?)\s*([pnuµmkKMG]?)([a-zA-ZΩ%°]*)\s*$",
        RegexOptions.Compiled);

    /// <summary>
    /// แปลงค่าที่ผู้ใช้พิมพ์ รองรับ prefix เช่น 1.5k, 3m, 100n, 50M (m = milli, M = mega) และหน่วยต่อท้าย (V, A, s, Ω ...)
    /// percent = true: ลงท้ายด้วย % จะหาร 100 (ใช้กับ limit ที่เครื่องเก็บเป็นสัดส่วน 0.001~0.999)
    /// </summary>
    public static bool TryParseEng(string? input, out double value, bool percent = false)
    {
        value = 0;
        var m = EngRe.Match(input ?? "");
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, Inv, out var v)) return false;
        var mult = m.Groups[2].Value switch
        {
            "p" => 1e-12,
            "n" => 1e-9,
            "u" or "µ" => 1e-6,
            "m" => 1e-3,
            "k" or "K" => 1e3,
            "M" => 1e6,
            "G" => 1e9,
            _ => 1.0,
        };
        v *= mult;
        // ช่องเปอร์เซ็นต์: พิมพ์ 10 หรือ 10% = 10% (เครื่องเก็บเป็นสัดส่วน 0.1)
        if (percent) v /= 100;
        value = v;
        return double.IsFinite(v);
    }

    static readonly (double Scale, string Prefix)[] Prefixes =
    {
        (1e9, "G"), (1e6, "M"), (1e3, "k"), (1, ""), (1e-3, "m"), (1e-6, "u"), (1e-9, "n"), (1e-12, "p"),
    };

    /// <summary>แสดงค่าแบบ engineering เช่น 1500 → "1.5k"</summary>
    public static string FormatEng(double v)
    {
        if (v == 0) return "0";
        var a = Math.Abs(v);
        foreach (var (scale, prefix) in Prefixes)
        {
            if (a >= scale * 0.9995 || scale == 1e-12)
                return (v / scale).ToString("0.####", Inv) + prefix;
        }
        return v.ToString("G6", Inv);
    }
}
