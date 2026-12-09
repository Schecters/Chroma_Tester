using System.Text.RegularExpressions;

namespace Chroma19036.Core.Protocol;

public enum ParamKind { Number, Int, Text, Channel, Choice, Bool, Group, ReadOnly }

/// <summary>
/// พารามิเตอร์ 1 ช่องที่อ่าน / เขียนกับเครื่องได้
/// Path = ส่วนต่อท้าย (step: ต่อจาก SAF:STEP&lt;n&gt;:&lt;MODE&gt;: / system: เต็ม)
/// Tokens = คำพิเศษที่ใส่แทนตัวเลขได้ เช่น OFF, CONTinue, KEY, DEFault
/// Percent = เครื่องเก็บเป็นสัดส่วน 0.001~0.999 (พิมพ์ 10 หรือ 10% = 10%)
/// </summary>
public sealed record ParamDef(
    string Path,
    string Label,
    ParamKind Kind,
    string Unit = "",
    double? Min = null,
    double? Max = null,
    string[]? Tokens = null,
    string[]? Choices = null,
    string Section = "",
    bool Percent = false,
    bool QuotedChoice = false,
    int MaxLen = 0,
    string? Note = null);

public sealed record ParamCheck(bool Ok, string Scpi, string? Error);

public static class ParamValue
{
    static readonly Regex ChannelRe = new(@"^[@()0-9,:\s]+$", RegexOptions.Compiled);
    static readonly Regex GroupRe = new(@"^\s*(\d+)\s*,\s*(\d+)\s*$", RegexOptions.Compiled);

    /// <summary>รูปย่อของ token เช่น CONTinue → CONT</summary>
    public static string Short(string token)
    {
        var s = new string(token.Where(c => !char.IsLower(c)).ToArray());
        return s.Length > 0 ? s : token.ToUpperInvariant();
    }

    static bool IsValidChannel(int ch) => ch == 0 || ch is >= 1 and <= 10 or >= 101 and <= 116 or >= 201 and <= 216;

    /// <summary>ตรวจค่าที่ผู้ใช้พิมพ์ แล้วแปลงเป็นค่าที่ส่งให้เครื่อง</summary>
    public static ParamCheck ToScpi(ParamDef p, string? input)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) return new(false, "", "ยังไม่ได้ใส่ค่า");
        if (s.Contains('\n') || s.Contains('\r') || s.Contains(';')) return new(false, "", "มีตัวอักษรที่ใช้ไม่ได้");

        if (p.Tokens is { Length: > 0 })
        {
            foreach (var t in p.Tokens)
            {
                if (s.Equals(Short(t), StringComparison.OrdinalIgnoreCase) || s.Equals(t, StringComparison.OrdinalIgnoreCase))
                    return new(true, Short(t), null);
            }
        }

        switch (p.Kind)
        {
            case ParamKind.Number:
            case ParamKind.Int:
            {
                if (!Scpi.TryParseEng(s, out var v, p.Percent))
                {
                    var tokens = p.Tokens is { Length: > 0 } ? " หรือ " + string.Join(" / ", p.Tokens.Select(Short)) : "";
                    return new(false, "", $"ต้องเป็นตัวเลข (ใส่ k, m, u ได้){tokens}");
                }
                if (p.Kind == ParamKind.Int && Math.Abs(v - Math.Round(v)) > 1e-9) return new(false, "", "ต้องเป็นจำนวนเต็ม");
                if (p.Min is { } min && v < min - Math.Abs(min) * 1e-9)
                    return new(false, "", $"น้อยกว่าค่าต่ำสุด {Scpi.FormatEng(min)}{p.Unit}");
                if (p.Max is { } max && v > max + Math.Abs(max) * 1e-9)
                    return new(false, "", $"มากกว่าค่าสูงสุด {Scpi.FormatEng(max)}{p.Unit}");
                return new(true, Scpi.Fmt(p.Kind == ParamKind.Int ? Math.Round(v) : v), null);
            }
            case ParamKind.Text:
                if (s.Contains('"')) return new(false, "", "ห้ามมีเครื่องหมาย \"");
                if (s.Any(c => c < 0x20 || c > 0x7e)) return new(false, "", "ใช้ได้เฉพาะตัวอักษรภาษาอังกฤษ / ตัวเลข");
                if (p.MaxLen > 0 && s.Length > p.MaxLen) return new(false, "", $"ยาวได้ไม่เกิน {p.MaxLen} ตัวอักษร");
                return new(true, Scpi.Quote(s), null);
            case ParamKind.Channel:
                if (!ChannelRe.IsMatch(s)) return new(false, "", "รูปแบบ channel เช่น (@1(1,3,5:7)) หรือ (@1(1),2(2:4))");
                return new(true, s.Replace(" ", ""), null);
            case ParamKind.Choice:
            {
                var c = (p.Choices ?? Array.Empty<string>()).FirstOrDefault(x =>
                    s.Equals(x, StringComparison.OrdinalIgnoreCase) || s.Equals(Short(x), StringComparison.OrdinalIgnoreCase));
                if (c == null) return new(false, "", "เลือกได้: " + string.Join(" / ", p.Choices ?? Array.Empty<string>()));
                return new(true, p.QuotedChoice ? Scpi.Quote(c) : Short(c), null);
            }
            case ParamKind.Bool:
                return s.ToUpperInvariant() switch
                {
                    "ON" or "1" or "TRUE" => new(true, "ON", null),
                    "OFF" or "0" or "FALSE" => new(true, "OFF", null),
                    _ => new(false, "", "ใส่ ON หรือ OFF"),
                };
            case ParamKind.Group:
            {
                var m = GroupRe.Match(s);
                if (!m.Success) return new(false, "", "ใส่เป็น high,low เช่น 1,2 (0 = ไม่ใช้)");
                var h = int.Parse(m.Groups[1].Value);
                var l = int.Parse(m.Groups[2].Value);
                if (!IsValidChannel(h) || !IsValidChannel(l)) return new(false, "", "channel ต้องเป็น 0, 1-10, 101-116, 201-216");
                return new(true, $"{h},{l}", null);
            }
            default:
                return new(false, "", "ช่องนี้อ่านอย่างเดียว");
        }
    }

    /// <summary>แปลงคำตอบจากเครื่องเป็น (ค่าแสดงพร้อมหน่วย, ค่าสำหรับช่องแก้ไข)</summary>
    public static (string Display, string Edit) FromScpi(ParamDef p, string? raw)
    {
        raw = (raw ?? "").Trim();
        switch (p.Kind)
        {
            case ParamKind.Number:
            case ParamKind.Int:
            {
                if (Scpi.IsOff(raw) || Scpi.IsInf(raw))
                {
                    var token = p.Tokens is { Length: > 0 } ? Short(p.Tokens[0]) : (Scpi.IsOff(raw) ? "OFF" : "INF");
                    return (token, token);
                }
                if (!Scpi.TryNum(raw, out var v)) return (raw, raw);
                // เครื่องจริงตอบ 0 เมื่อตั้งเป็น OFF (ช่องที่ค่าต่ำสุด > 0)
                if (v == 0 && p.Min is > 0 && p.Tokens?.Any(t => Short(t) == "OFF") == true) return ("OFF", "OFF");
                if (p.Percent)
                {
                    var pct = (v * 100).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "%";
                    return (pct, pct);
                }
                var plain = p.Unit is "s" or "°" or "ppm";
                var eng = p.Kind == ParamKind.Int
                    ? Math.Round(v).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : plain ? v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : Scpi.FormatEng(v);
                return (eng + (p.Unit.Length > 0 ? " " + p.Unit : ""), eng);
            }
            case ParamKind.Bool:
            {
                var on = raw == "1" || raw.Equals("ON", StringComparison.OrdinalIgnoreCase);
                return on ? ("ON", "ON") : ("OFF", "OFF");
            }
            case ParamKind.Choice:
            {
                var u = Scpi.Unquote(raw).ToUpperInvariant();
                if (Scpi.TryNum(u, out var cv) && !Scpi.IsSpecial(cv))
                    u = cv.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var c = (p.Choices ?? Array.Empty<string>()).FirstOrDefault(x =>
                    u == x.ToUpperInvariant() || u == Short(x) || (u.Length >= 3 && x.ToUpperInvariant().StartsWith(u)));
                return c != null ? (c, c) : (u, u);
            }
            case ParamKind.Group:
            {
                var parts = Scpi.SplitList(raw);
                var v = parts.Length >= 3 ? $"{parts[1]},{parts[2]}" : raw;
                return (v, v);
            }
            case ParamKind.Text:
            {
                var t = Scpi.Unquote(raw);
                return (t, t);
            }
            default:
                return (raw, raw);
        }
    }
}
