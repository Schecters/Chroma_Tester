using Chroma19036.Core.Protocol;
using Chroma19036.Core.Transport;

namespace Chroma19036.Core;

/// <summary>
/// คำสั่งระดับเครื่อง Chroma 19036 (คู่มือบทที่ 7) — ไม่ถือ state ของรอบเทส
/// เรียกทีละคำสั่งเท่านั้น (TesterService เป็นคนเข้าคิวให้)
/// </summary>
public sealed class Chroma19036Client
{
    readonly TcpScpiTransport t;

    public Chroma19036Client(TcpScpiTransport transport) => t = transport;

    public TcpScpiTransport Transport => t;

    /// <summary>
    /// ตั้งจาก TesterService ตอนทำงานยาว ๆ (อ่าน step ทั้งหมด ฯลฯ) — ถูกยกเลิกเมื่อกด STOP / START
    /// เช็ค "ระหว่าง" คำสั่งเท่านั้น (ไม่ตัดกลางคำตอบ จะได้ไม่มีคำตอบค้าง)
    /// </summary>
    public CancellationToken YieldToken { get; set; }

    void CheckYield() => YieldToken.ThrowIfCancellationRequested();

    /// <summary>จำนวน query ต่อบรรทัด (เครื่องตอบรวมกันคั่นด้วย ;)</summary>
    public int BatchSize { get; set; } = 12;

    /// <summary>
    /// ส่งหลาย query ในบรรทัดเดียว "A?;:B?;:C?" → คำตอบ "a;b;c"
    /// ถ้าจำนวนคำตอบไม่ตรง (มี query ที่เครื่องไม่รองรับ) → ล้าง error แล้วถามทีละคำสั่ง (QSafe)
    /// </summary>
    /// <remarks>
    /// เครื่องหยุดทั้งบรรทัดที่ query แรกที่ไม่รู้จัก: ตอบ k ค่า (k &lt; จำนวนที่ถาม) + error -113
    /// → query ลำดับที่ k (นับจาก 0) คือตัวที่ไม่รองรับแน่นอน — จำทันที แล้วถามที่เหลือต่อเป็นบรรทัดใหม่
    ///   (ไม่ต้องถามทีละตัวจนเจอ timeout 2 วิ + ต่อใหม่ ทุกคำสั่ง — FW 3.01 ไม่มี TIME:SWITCH, IWT DPRAT / DRA / DFREQ)
    /// ทุกบรรทัดขึ้นต้นด้วย SAF:STAT? (ตอบแน่) → query ตัวแรกไม่รองรับก็ยังได้คำตอบ 1 ค่า ไม่เงียบทั้งบรรทัด
    /// error อื่น / ตอบเกิน / เงียบทั้งบรรทัด → ถอยไปถามทีละตัวแบบเดิม
    /// </remarks>
    const string Sentinel = "SAF:STAT?";

    public async Task<string?[]> QBatchAsync(IReadOnlyList<string> queries, CancellationToken ct)
    {
        var result = new string?[queries.Count];
        // query ที่รู้แล้วว่าเครื่องนี้ไม่รองรับ → ข้าม (คืน null) ไม่ต้องรอ timeout + ต่อใหม่ทุกครั้ง
        var pending = new Queue<int>(Enumerable.Range(0, queries.Count).Where(i => !IsKnownUnsupported(queries[i])));
        while (pending.Count > 0)
        {
            CheckYield();
            // ตัดชุดใหม่ทุกรอบ (ตัวที่เพิ่งรู้ว่าไม่รองรับถูกเอาออกไปแล้ว)
            var idx = new List<int>();
            var len = 0;
            foreach (var i in pending)
            {
                if (idx.Count >= BatchSize || len + queries[i].Length + 2 >= TcpScpiTransport.MaxCommandLength) break;
                idx.Add(i);
                len += queries[i].Length + 2;
            }
            if (idx.Count == 0) idx.Add(pending.Peek());
            var chunk = idx.Select(i => queries[i]).ToList();

            // ขึ้นต้นบรรทัดด้วยคำสั่งที่ตอบแน่ (SAF:STAT?) → ถึง query ตัวแรกไม่รองรับ เครื่องก็ยังตอบ 1 ค่า
            // = รู้ทันทีว่าตัวไหนไม่รองรับ ไม่ต้องรอ timeout + ต่อใหม่
            // ใช้ timeout สั้นของตัวเอง ไม่ใช่ค่า timeout คำสั่งที่ผู้ใช้ตั้ง (ตั้ง 30 วิ = query ที่ไม่รองรับรอ 30 วิ)
            var raw = await QSafe(Sentinel + ";:" + string.Join(";:", chunk), ct, Math.Max(ProbeTimeoutMs, 400 * (chunk.Count + 1)));
            if (raw == null)
            {
                await AskEachAsync(idx, chunk); // เงียบทั้งบรรทัด (ผิดปกติ) → ถามทีละตัวแบบเดิม
                continue;
            }

            var split = SplitReplies(raw).Skip(1).ToList(); // ตัดคำตอบของ SAF:STAT? ออก
            if (split.Count == chunk.Count)
            {
                for (var i = 0; i < chunk.Count; i++) result[idx[i]] = split[i];
                foreach (var _ in idx) pending.Dequeue();
                continue;
            }
            if (split.Count < chunk.Count)
            {
                var errors = await DrainErrorsAsync(ct);
                if (errors.Any(e => e.Code == -113) && errors.All(e => e.Code != -114))
                {
                    var k = split.Count;
                    for (var i = 0; i < k; i++) result[idx[i]] = split[i];
                    for (var i = 0; i <= k; i++) pending.Dequeue();
                    MarkUnsupported(chunk[k], definite: true);
                    continue;
                }
            }
            // ตอบเกิน / error อื่น → ถามทีละตัว
            await AskEachAsync(idx, chunk);
        }
        return result;

        async Task AskEachAsync(List<int> idx, List<string> chunk)
        {
            for (var i = 0; i < chunk.Count; i++)
            {
                CheckYield();
                pending.Dequeue();
                result[idx[i]] = await QSafe(chunk[i], ct);
            }
        }
    }

    /// <summary>
    /// timeout ตอน "ลองถาม" query ที่อาจไม่รองรับ (batch / ถามทีละตัวใน QBatchAsync) — เครื่องจริงตอบ ~250 ms
    /// แยกจาก timeout คำสั่งทั่วไป เพื่อไม่ให้ query ที่ไม่รองรับรอนานตามค่าที่ตั้งไว้สูง
    /// </summary>
    public static int ProbeTimeoutMs { get; set; } = 2000;

    // ---- จำ query ที่เครื่องไม่รองรับ (แยกตาม *IDN? — FW ต่างกันรองรับต่างกัน) ----
    // static เพราะ engine สร้าง client ใหม่ทุกครั้งที่ต่อใหม่
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> unsupported = new();
    static readonly System.Text.RegularExpressions.Regex stepNo =
        new(@"STEP\d+(\.\d+)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly object storeLock = new();
    static string? storePath;
    string deviceKey = "";

    /// <summary>
    /// ไฟล์เก็บรายการ query ที่เครื่องไม่รองรับ (1 บรรทัด = "IDN|query") — ตั้งแล้วจำข้ามการเปิดโปรแกรม
    /// ลบไฟล์ = ให้ลองถามใหม่ทั้งหมด (เช่น หลังอัปเดต FW — IDN เปลี่ยนก็ถามใหม่เองอยู่แล้ว)
    /// </summary>
    public static void UseUnsupportedStore(string path)
    {
        lock (storeLock)
        {
            storePath = path;
            try
            {
                if (File.Exists(path))
                    foreach (var line in File.ReadAllLines(path))
                        if (line.Contains('|')) unsupported.TryAdd(line.Trim(), 0);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    string UnsupportedKey(string query) => deviceKey + "|" + stepNo.Replace(query.Trim().ToUpperInvariant(), "STEP#");

    bool IsKnownUnsupported(string query) => unsupported.ContainsKey(UnsupportedKey(query));

    /// <summary>จำนวน query ที่จำไว้ว่าไม่รองรับ (ทุกเครื่อง)</summary>
    public static int UnsupportedCount => unsupported.Count;

    /// <summary>ล้างรายการ query ที่ไม่รองรับ (ทั้งในหน่วยความจำและไฟล์) — ครั้งถัดไปจะลองถามใหม่</summary>
    public static void ClearUnsupported()
    {
        lock (storeLock)
        {
            unsupported.Clear();
            strikes.Clear();
            try
            {
                if (storePath != null && File.Exists(storePath)) File.Delete(storePath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ต้องไม่ตอบ + -113 ครบ 2 ครั้ง (คนละรอบการอ่าน) ถึงจะจำ — กันพลาดจาก error ค้าง / เครื่องสะดุดครั้งเดียว
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> strikes = new();
    const int StrikesToMark = 2;

    /// <param name="definite">true = รู้ตำแหน่งแน่ชัดจาก batch (เครื่องตอบถึงตัวก่อนหน้า + -113) → จำทันทีไม่ต้องรอครบ 2 ครั้ง</param>
    void MarkUnsupported(string query, bool definite = false)
    {
        var key = UnsupportedKey(query);
        if (!definite && strikes.AddOrUpdate(key, 1, (_, n) => n + 1) < StrikesToMark) return;
        strikes.TryRemove(key, out _);
        if (!unsupported.TryAdd(key, 0)) return;
        lock (storeLock)
        {
            try
            {
                if (storePath != null) File.AppendAllLines(storePath, new[] { key });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        t.LogInfo($"เครื่องไม่รองรับ {query} → ครั้งต่อไปข้ามคำสั่งนี้{(storePath != null ? "" : " (จนกว่าจะเปิดโปรแกรมใหม่)")}");
    }

    /// <summary>แยกคำตอบหลายตัวที่คั่นด้วย ; (ไม่ตัดใน "...")</summary>
    public static List<string> SplitReplies(string raw)
    {
        var list = new List<string>();
        var inQ = false;
        var startIdx = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '"') inQ = !inQ;
            else if (raw[i] == ';' && !inQ)
            {
                list.Add(raw[startIdx..i].Trim());
                startIdx = i + 1;
            }
        }
        list.Add(raw[startIdx..].Trim());
        return list;
    }

    public Task<string> Q(string cmd, CancellationToken ct, int? timeoutMs = null) => t.QueryAsync(cmd, ct, timeoutMs);

    public Task W(string cmd, CancellationToken ct) => t.WriteAsync(cmd, ct);

    /// <summary>
    /// query ที่ "อาจไม่รองรับ" (FW เก่า / ไม่มี option): เครื่องไม่ตอบ = ต่อใหม่ ล้าง error แล้วคืน null
    /// ใช้เฉพาะตอนไม่ได้เทสอยู่ (การต่อใหม่ระหว่างเทสต้องส่ง STOP ก่อน — TesterService ดูแล)
    /// </summary>
    /// timeout default = ProbeTimeoutMs (ไม่ใช่ค่า timeout คำสั่งที่ผู้ใช้ตั้ง) · คำสั่งที่จำไว้ว่าไม่รองรับ → คืน null ทันที
    public async Task<string?> QSafe(string cmd, CancellationToken ct, int? timeoutMs = null)
    {
        if (IsKnownUnsupported(cmd)) return null;
        var (reply, errors) = await QSafeCore(cmd, ct, timeoutMs ?? ProbeTimeoutMs);
        // เครื่องไม่ตอบ + error -113 "Undefined header" = ไม่มีคำสั่งนี้
        // error อื่น (-114 step ไม่มี, -2xx สถานะเครื่อง, error ค้างจากคำสั่งก่อน) ห้ามจำ
        if (reply == null && errors is { Count: > 0 } && errors.Any(e => e.Code == -113) && errors.All(e => e.Code != -114))
            MarkUnsupported(cmd);
        else if (reply != null)
            strikes.TryRemove(UnsupportedKey(cmd), out _);
        return reply;
    }

    async Task<(string? Reply, List<ScpiError>? Errors)> QSafeCore(string cmd, CancellationToken ct, int? timeoutMs)
    {
        try
        {
            return (await t.QueryAsync(cmd, ct, timeoutMs), null);
        }
        catch (ScpiTimeoutException)
        {
            await t.ConnectAsync(ct);
            return (null, await DrainErrorsAsync(ct));
        }
    }

    public async Task<List<ScpiError>> DrainErrorsAsync(CancellationToken ct)
    {
        var list = new List<ScpiError>();
        for (var i = 0; i < 12; i++)
        {
            var e = Scpi.ParseError(await t.QueryAsync("SYST:ERR?", ct));
            if (e.Code == 0) break;
            list.Add(e);
        }
        return list;
    }

    /// <summary>ส่งคำสั่ง (ไม่มีคำตอบ) แล้วอ่าน error queue ทันที (ใช้เป็นตัว sync ด้วย)</summary>
    public async Task<List<ScpiError>> WriteCheckedAsync(string cmd, CancellationToken ct)
    {
        await t.WriteAsync(cmd, ct);
        return await DrainErrorsAsync(ct);
    }

    public async Task<IdnInfo> IdentifyAsync(CancellationToken ct)
    {
        var raw = await Q("*IDN?", ct);
        deviceKey = raw.Trim();
        var p = Scpi.SplitList(raw);
        var fw = p.Length > 3 ? p[3] : "";
        var digits = new string(fw.SkipWhile(c => !char.IsDigit(c)).TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
        Scpi.TryNum(digits, out var fwNum);
        return new IdnInfo(raw, p.ElementAtOrDefault(0) ?? "", p.ElementAtOrDefault(1) ?? "", p.ElementAtOrDefault(2) ?? "", fw, fwNum);
    }

    public async Task<bool> IsRunningAsync(CancellationToken ct) =>
        (await Q("SAF:STAT?", ct)).Trim().ToUpperInvariant().StartsWith("RUN");

    public const string FetchItems = "STEP,MODE,MET1,MET2,MET3,TLE";

    public async Task<LiveReading> FetchAsync(CancellationToken ct)
    {
        var p = Scpi.SplitList(await Q("SAF:FETC? " + FetchItems, ct));
        var mode = Modes.Normalize(p.ElementAtOrDefault(1));
        var defs = MeterageMap.For(mode);
        var mets = new List<MetValue>();
        for (var i = 0; i < 3; i++)
        {
            var raw = p.ElementAtOrDefault(2 + i) ?? "";
            if (i < defs.Count) mets.Add(new MetValue(defs[i].Label, defs[i].Unit, raw));
            else if (raw.Length > 0 && !Scpi.IsOff(raw)) mets.Add(new MetValue($"MET{i + 1}", "", raw));
        }
        return new LiveReading(Scpi.Int(p.ElementAtOrDefault(0)), mode, mets, Scpi.Num(p.ElementAtOrDefault(5)), DateTimeOffset.Now);
    }

    public async Task<(int Main, int Total)> StepCountAsync(CancellationToken ct)
    {
        var total = Scpi.Int(await QSafe("SAF:SNUM?", ct)) ?? 0;
        var main = Scpi.Int(await QSafe("SAF:SNUM:MAIN?", ct)) ?? total;
        return (main, total);
    }

    /// <summary>อ่านผลหลังเทสจบ (คู่มือ 7.5.3 SAF:RES:...)</summary>
    public async Task<RunReadout> ReadResultsAsync(bool useState, CancellationToken ct)
    {
        var r = new RunReadout
        {
            Completed = (await Q("SAF:RES:COMP?", ct)).Trim().StartsWith('1'),
            Total = Scpi.Int(await Q("SAF:RES:TOT?", ct)) ?? 0,
        };
        var modes = Scpi.SplitList(await Q("SAF:RES:ALL:MODE?", ct)).Select(Modes.Normalize).ToArray();
        var states = Scpi.SplitList(await Q(useState ? "SAF:RES:ALL:STAT?" : "SAF:RES:ALL?", ct));
        var metCount = modes.Any(m => m == "IWT") ? 8 : 5;
        var mets = new string[metCount][];
        for (var m = 0; m < metCount; m++) mets[m] = Scpi.SplitList(await Q($"SAF:RES:ALL:MET{m + 1}?", ct));
        var times = Scpi.SplitList(await Q("SAF:RES:ALL:TIME:TEST?", ct));

        for (var i = 0; i < modes.Length; i++)
        {
            var mode = modes[i];
            var step = new StepResult
            {
                Index = i + 1,
                Mode = mode,
                StateRaw = states.ElementAtOrDefault(i) ?? "",
                TestTime = Scpi.Num(times.ElementAtOrDefault(i)),
            };
            if (useState)
            {
                var items = ResultStateMap.Parse(step.StateRaw);
                step.Outcome = ResultStateMap.Outcome(items);
                var fails = items.Where(x => x.IsFail).Select(x => x.Text).ToList();
                step.Text = fails.Count > 0 ? string.Join(" + ", fails) : string.Join(" + ", items.Select(x => x.Text));
            }
            else
            {
                (step.Outcome, step.Text) = ResultStateMap.DecodeLegacy(mode, step.StateRaw);
            }
            var defs = MeterageMap.For(mode);
            for (var m = 0; m < defs.Count && m < metCount; m++)
                step.Mets.Add(new MetValue(defs[m].Label, defs[m].Unit, mets[m].ElementAtOrDefault(i) ?? ""));
            r.Steps.Add(step);
        }
        return r;
    }

    /// <summary>waveform ของ step IWT (512 จุด, หน่วย V)</summary>
    public async Task<List<double>?> ReadIwtWaveformAsync(int step, CancellationToken ct)
    {
        var raw = await QSafe($"SAF:RES:STEP{step}:IWT:WAV:VOLT?", ct, 5000);
        if (raw == null) return null;
        var list = Scpi.SplitList(raw).Select(Scpi.Num).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return list.Count > 0 ? list : null;
    }

    /// <summary>
    /// waveform ของ step IWT / IWT COMPARE: Sample (มาตรฐานจาก SAMPLE GET) และ waveform ของการเทสครั้งล่าสุด (IWT เท่านั้น)
    /// ค่า 512 จุด หน่วย V / ไม่มี = null
    /// </summary>
    public async Task<(List<double>? Sample, List<double>? Last)> ReadImpulseWavesAsync(int main, int? sub, string mode, CancellationToken ct)
    {
        CheckYield();
        var node = Modes.Node(mode);
        var sample = ToPoints(await QSafe($"{Prefix(main, sub)}:{node}:CORR:SAMP:VOLT?", ct, 5000));
        List<double>? last = null;
        if (mode == "IWT")
        {
            CheckYield();
            var res = sub is null ? $"SAF:RES:STEP{main}" : $"SAF:RES:STEP{main}:SUB{sub}";
            last = ToPoints(await QSafe($"{res}:IWT:WAV:VOLT?", ct, 5000));
        }
        await DrainErrorsAsync(ct); // ยังไม่มี waveform เครื่องอาจขึ้น error ไว้ ไม่ต้องค้างคิว
        return (sample, last);
    }

    static List<double>? ToPoints(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var list = Scpi.SplitList(raw).Select(Scpi.Num).Where(v => v.HasValue)
            .Select(v => v!.Value).ToList();
        return list.Count > 1 && list.Any(v => v != 0) ? list : null;
    }

    public static string Prefix(int main, int? sub) => sub is null ? $"SAF:STEP{main}" : $"SAF:STEP{main}:SUB{sub}";

    public async Task<StepDefinition> ReadStepAsync(int main, int? sub, CancellationToken ct)
    {
        CheckYield();
        var prefix = Prefix(main, sub);
        var mode = Modes.Normalize(await Q(prefix + ":MODE?", ct));
        var def = new StepDefinition { Main = main, Sub = sub, Mode = mode };
        if (sub is null) def.SubCount = Scpi.Int(await QSafe(prefix + ":SNUM?", ct)) ?? 0;
        var node = Modes.Node(mode);
        var defs = StepParamMap.For(mode);
        def.Params.AddRange(await ReadParamsAsync(defs, defs.Select(p => $"{prefix}:{node}:{p.Path}?").ToList(), ct));
        return def;
    }

    /// <summary>อ่านหลายช่องแบบ batch</summary>
    public async Task<List<ParamValueRead>> ReadParamsAsync(IReadOnlyList<ParamDef> defs, IReadOnlyList<string> queries, CancellationToken ct)
    {
        var raws = await QBatchAsync(queries, ct);
        var list = new List<ParamValueRead>();
        for (var i = 0; i < defs.Count; i++)
        {
            var v = ParamValueRead.From(defs[i]);
            if (raws[i] == null)
                v.Error = IsKnownUnsupported(queries[i]) ? "เครื่องนี้ไม่มีคำสั่งนี้ (FW รุ่นนี้ไม่รองรับ) — ตั้งที่หน้าเครื่องไม่ได้ / ไม่ใช้" : "เครื่องไม่ตอบ (อาจไม่รองรับ)";
            else
            {
                v.Raw = raws[i]!;
                (v.Display, v.Edit) = ParamValue.FromScpi(defs[i], raws[i]);
            }
            list.Add(v);
        }
        return list;
    }

    public async Task<ParamValueRead> ReadParamAsync(ParamDef p, string query, CancellationToken ct)
    {
        var v = ParamValueRead.From(p);
        var raw = await QSafe(query, ct);
        if (raw == null)
        {
            v.Error = "เครื่องไม่ตอบ (อาจไม่รองรับ)";
            return v;
        }
        v.Raw = raw;
        (v.Display, v.Edit) = ParamValue.FromScpi(p, raw);
        return v;
    }

    public async Task<List<StepDefinition>> ReadAllStepsAsync(CancellationToken ct)
    {
        var (main, _) = await StepCountAsync(ct);
        var list = new List<StepDefinition>();
        for (var n = 1; n <= main; n++)
        {
            CheckYield();
            var s = await ReadStepAsync(n, null, ct);
            list.Add(s);
            for (var sub = 1; sub <= s.SubCount; sub++) list.Add(await ReadStepAsync(n, sub, ct));
        }
        return list;
    }

    /// <summary>เขียนพารามิเตอร์ทีละช่อง → อ่าน error → อ่านค่ากลับมาแสดง</summary>
    public async Task<List<ParamWriteResult>> WriteParamsAsync(
        IReadOnlyList<ParamDef> defs, Func<ParamDef, string> pathOf, IDictionary<string, string> values, CancellationToken ct)
    {
        var results = new List<ParamWriteResult>();
        foreach (var (path, input) in values)
        {
            CheckYield();
            var p = defs.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            var r = new ParamWriteResult { Path = path };
            results.Add(r);
            if (p == null)
            {
                r.Error = "ไม่รู้จักช่องนี้";
                continue;
            }
            var check = ParamValue.ToScpi(p, input);
            if (!check.Ok)
            {
                r.Error = check.Error;
                continue;
            }
            var full = pathOf(p);
            r.Sent = $"{full} {check.Scpi}";
            var errs = await WriteCheckedAsync(r.Sent, ct);
            r.Ok = errs.Count == 0;
            if (errs.Count > 0) r.Error = string.Join("; ", errs.Select(e => e.ToString()));
            var back = await QSafe(full + "?", ct);
            if (back != null) r.Display = ParamValue.FromScpi(p, back).Display;
        }
        return results;
    }

    public async Task<List<ProgramInfo>> ReadProgramsAsync(int from, int count, CancellationToken ct)
    {
        var idx = Enumerable.Range(from, Math.Max(0, Math.Min(count, 201 - from))).ToList();
        var queries = idx.SelectMany(i => new[] { $"MEM:STAT:DEF:NAME? {i}", $"MEM:STAT:SNUM? {i}" }).ToList();
        var raws = await QBatchAsync(queries, ct);
        return idx.Select((n, k) => new ProgramInfo(n, Scpi.Unquote(raws[2 * k] ?? ""), Scpi.Int(raws[2 * k + 1]))).ToList();
    }
}
