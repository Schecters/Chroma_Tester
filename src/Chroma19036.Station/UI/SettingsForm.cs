using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Chroma19036.Core;
using Chroma19036.Core.Plc;
using Chroma19036.Station.Services;

namespace Chroma19036.Station.UI;

/// <summary>
/// หน้าตั้งค่า (แท็บ): ทั่วไป / Chroma 19036 / PLC Delta / Server & API
/// PLC แก้ได้เฉพาะโหมด Manual + เครื่องว่าง (เหมือน PUT /config/plc) · API key เก็บด้วย DPAPI
/// </summary>
public sealed class SettingsForm : Form
{
    sealed record SignalRow(string Key, string Label, bool Bit, bool Required, Func<PlcConfig, PlcAddress?> Get, Action<PlcConfig, PlcAddress?> Set);

    static readonly SignalRow[] Signals =
    {
        new("start", "Start (PLC → เครื่อง) ขอเริ่มเทส", true, true, c => c.Signals.Start, (c, a) => c.Signals.Start = a),
        new("stop", "Stop (PLC → เครื่อง) หยุดด่วน", true, false, c => c.Signals.Stop, (c, a) => c.Signals.Stop = a),
        new("busy", "Busy (เครื่อง → PLC) กำลังเทส", true, true, c => c.Signals.Busy, (c, a) => c.Signals.Busy = a),
        new("done", "Done (เครื่อง → PLC) เทสจบ", true, true, c => c.Signals.Done, (c, a) => c.Signals.Done = a),
        new("error", "Error (เครื่อง → PLC) เริ่มไม่ได้", true, true, c => c.Signals.Error, (c, a) => c.Signals.Error = a),
        new("result", "Result 1 PASS · 2 FAIL · 3 ABORT · 4 ERROR", false, true, c => c.Signals.Result, (c, a) => c.Signals.Result = a),
        new("failStep", "Fail step (step แรกที่ FAIL)", false, false, c => c.Signals.FailStep, (c, a) => c.Signals.FailStep = a),
        new("failCode", "Fail code (เช่น 304 / 90xx)", false, false, c => c.Signals.FailCode, (c, a) => c.Signals.FailCode = a),
        new("memoryNo", "Memory no.", false, false, c => c.Signals.MemoryNo, (c, a) => c.Signals.MemoryNo = a),
        new("heartbeat", "Heartbeat (+1 ทุก 1 วิ)", false, false, c => c.Signals.Heartbeat, (c, a) => c.Signals.Heartbeat = a),
    };

    static readonly SignalRow[] OeeSignals =
    {
        new("run", "เครื่องเดิน (Run)", true, false, c => c.Oee!.Run, (c, a) => c.Oee!.Run = a),
        new("alarm", "Alarm", true, false, c => c.Oee!.Alarm, (c, a) => c.Oee!.Alarm = a),
        new("plannedStop", "หยุดตามแผน", true, false, c => c.Oee!.PlannedStop, (c, a) => c.Oee!.PlannedStop = a),
        new("alarmCode", "รหัส alarm", false, false, c => c.Oee!.AlarmCode, (c, a) => c.Oee!.AlarmCode = a),
        new("total", "ยอดผลิตรวม (counter)", false, false, c => c.Oee!.Total, (c, a) => c.Oee!.Total = a),
        new("ok", "ยอด OK (counter)", false, false, c => c.Oee!.Ok, (c, a) => c.Oee!.Ok = a),
        new("ng", "ยอด NG (counter)", false, false, c => c.Oee!.Ng, (c, a) => c.Oee!.Ng = a),
        new("idealCtMs", "Ideal cycle time (ms)", false, false, c => c.Oee!.IdealCtMs, (c, a) => c.Oee!.IdealCtMs = a),
    };

    readonly StationApp app;

    // ทั่วไป
    readonly TextBox stationId = Box(), stationName = Box(), stationLine = Box();
    readonly TextBox myIp = new() { Width = 260, ReadOnly = true };
    readonly NumericUpDown heartbeatMin = Num(5, 1, 30);
    // Chroma
    readonly TextBox chromaHost = Box();
    readonly NumericUpDown chromaPort = Num(2101, 1, 65535), simPort = Num(2111, 1, 65535);
    readonly CheckBox useSim = new() { Text = "ใช้เครื่องจำลองในโปรแกรมนี้แทนเครื่องจริง (ทดสอบ)", AutoSize = true };
    readonly NumericUpDown cmdTimeout = Num(2000, 300, 30000), pollMs = Num(300, 100, 5000), maxRun = Num(120, 5, 3600), heartbeatMs = Num(2000, 500, 60000);
    readonly CheckBox readWaves = new() { Text = "อ่าน waveform ของ step IWT หลังเทสจบ (ช้าขึ้นเล็กน้อย)", AutoSize = true };
    // PLC
    readonly CheckBox usePlc = new() { Text = "ใช้ PLC (โหมด Auto)", AutoSize = true, Font = Theme.Ui(10, FontStyle.Bold) };
    readonly TextBox plcHost = Box();
    readonly NumericUpDown plcPort = Num(502, 1, 65535), unitId = Num(1, 0, 255), coilBase = Num(2048, 0, 65535), regBase = Num(4096, 0, 65535);
    readonly NumericUpDown plcPoll = Num(100, 20, 5000), oeePoll = Num(1000, 200, 60000), startToRun = Num(3000, 500, 60000), doneAck = Num(10000, 500, 600000);
    readonly ComboBox series = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly DataGridView signalGrid = Grid(), oeeGrid = Grid();
    readonly CheckBox useOee = new() { Text = "เก็บ OEE จาก PLC (สรุปส่ง server ทุกนาที)", AutoSize = true, Font = Theme.Ui(10, FontStyle.Bold), BackColor = Color.White };
    readonly Label plcLock = new() { AutoSize = true, ForeColor = Theme.Red, Font = Theme.Ui(10, FontStyle.Bold) };
    // Server / API
    readonly NumericUpDown httpsPort = Num(8443, 1, 65535);
    readonly TextBox serverUrl = Box(420), serverFp = Box(420);
    readonly TextBox apiKey = new() { Width = 420, UseSystemPasswordChar = true };
    readonly CheckBox showKey = new() { Text = "แสดง", AutoSize = true };

    bool plcEditable;
    bool loadingSeries;

    public const int TabGeneral = 0, TabChroma = 1, TabPlc = 2, TabServer = 3;

    public SettingsForm(StationApp app, int tab = TabGeneral)
    {
        this.app = app;
        Text = "ตั้งค่า Chroma Station";
        Font = Theme.Ui(10);
        Size = new Size(1060, 800);
        MinimumSize = new Size(820, 600);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;

        var pages = new[]
        {
            ("ทั่วไป", "ชื่อ / รหัสเครื่องที่ใช้ลงทะเบียนใน Dashboard", GeneralTab()),
            ("Chroma 19036", "IP / port ของเครื่องเทส และเวลาที่ใช้คุยกับเครื่อง", ChromaTab()),
            ("PLC (Delta)", "การเชื่อมต่อ Modbus TCP, address ของสัญญาณ Handshake และ OEE", PlcTab()),
            ("Server / API", "HTTPS API ของเครื่องนี้ และการส่งข้อมูลขึ้น Automation Dashboard", ServerTab()),
        };

        // ---- เมนูซ้าย ----
        var nav = new FlowLayoutPanel { Dock = DockStyle.Left, Width = 210, BackColor = Theme.Header, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(0, 12, 0, 0) };
        nav.Controls.Add(new Label { Text = "ตั้งค่า", ForeColor = Color.White, Font = Theme.Ui(16, FontStyle.Bold), AutoSize = true, Margin = new Padding(18, 4, 0, 14) });

        // ---- หัวของหน้า ----
        var pageTitle = new Label { Dock = DockStyle.Top, Height = 34, Font = Theme.Ui(15, FontStyle.Bold), ForeColor = Theme.Header, Padding = new Padding(22, 8, 0, 0) };
        var pageSub = new Label { Dock = DockStyle.Top, Height = 28, Font = Theme.Ui(10), ForeColor = Theme.Gray, Padding = new Padding(23, 2, 0, 0) };
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Back };
        var navButtons = new List<Button>();

        void Select(int i)
        {
            host.Controls.Clear();
            host.Controls.Add(pages[i].Item3);
            pageTitle.Text = pages[i].Item1;
            pageSub.Text = pages[i].Item2;
            for (var k = 0; k < navButtons.Count; k++)
            {
                navButtons[k].BackColor = k == i ? Theme.Blue : Theme.Header;
                navButtons[k].ForeColor = k == i ? Color.White : Color.FromArgb(203, 213, 225);
            }
        }

        for (var i = 0; i < pages.Length; i++)
        {
            var idx = i;
            var b = new Button
            {
                Text = "   " + pages[i].Item1, Width = 210, Height = 46, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft,
                Font = Theme.Ui(11, FontStyle.Bold), Margin = new Padding(0), Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(51, 65, 85);
            b.Click += (_, _) => Select(idx);
            navButtons.Add(b);
            nav.Controls.Add(b);
        }

        // ---- ปุ่มล่าง ----
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 60, BackColor = Color.White, Padding = new Padding(12, 10, 16, 10) };
        bottom.Paint += (_, e) => e.Graphics.DrawLine(new Pen(Color.FromArgb(226, 232, 240)), 0, 0, bottom.Width, 0);
        var save = Theme.FlatButton("💾  บันทึก", Theme.Blue, Color.White);
        save.Dock = DockStyle.Right;
        var cancel = Theme.FlatButton("ยกเลิก", Color.FromArgb(226, 232, 240), Color.FromArgb(30, 41, 59));
        cancel.Dock = DockStyle.Right;
        cancel.DialogResult = DialogResult.Cancel;
        var gap = new Panel { Dock = DockStyle.Right, Width = 10 };
        var hint = new Label { Dock = DockStyle.Fill, ForeColor = Theme.Gray, TextAlign = ContentAlignment.MiddleLeft, Text = "บันทึกแล้วมีผลทันที · Esc = ปิดโดยไม่บันทึก" };
        save.Click += async (_, _) => await SaveAsync(save);
        bottom.Controls.Add(hint);
        bottom.Controls.Add(cancel);
        bottom.Controls.Add(gap);
        bottom.Controls.Add(save);
        CancelButton = cancel;

        var right = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Back };
        right.Controls.Add(host);
        right.Controls.Add(pageSub);
        right.Controls.Add(pageTitle);
        right.Controls.Add(bottom);

        Controls.Add(right);
        Controls.Add(nav);
        Select(Math.Clamp(tab, 0, pages.Length - 1));
        LoadValues();
    }

    // ======================================================================
    // ตัวช่วยสร้างฟอร์ม
    // ======================================================================

    static TextBox Box(int width = 260) => new() { Width = width };

    static NumericUpDown Num(int value, int min, int max) => new() { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 120, ThousandsSeparator = false };

    static DataGridView Grid()
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
            BackgroundColor = Color.White, BorderStyle = BorderStyle.FixedSingle, EditMode = DataGridViewEditMode.EditOnEnter,
        };
        // ค่าที่ cell รับไม่ได้ → ไม่เด้งหน้าต่าง error ของ DataGridView (ตรวจตอนกดบันทึกอยู่แล้ว)
        g.DataError += (_, e) => e.ThrowException = false;
        g.Columns.Add(new DataGridViewCheckBoxColumn { Name = "use", HeaderText = "ใช้", FillWeight = 12 });
        g.Columns.Add(new DataGridViewTextBoxColumn { Name = "label", HeaderText = "สัญญาณ", ReadOnly = true, FillWeight = 80 });
        g.Columns.Add(new DataGridViewComboBoxColumn { Name = "type", HeaderText = "ชนิด", FillWeight = 22, FlatStyle = FlatStyle.Flat });
        // ใส่เป็น address Modbus ตรง ๆ (M = coil, D / D32 = holding register) — เก็บใน config เป็น M/D n = address − base
        g.Columns.Add(new DataGridViewTextBoxColumn { Name = "modbus", HeaderText = "Address (Modbus)", FillWeight = 40 });
        return g;
    }

    /// <summary>ตารางฟอร์ม 2 คอลัมน์ (ป้าย / ช่อง + คำอธิบาย)</summary>
    static TableLayoutPanel Form2()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(0), BackColor = Color.White };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return t;
    }

    static void Row(TableLayoutPanel t, string label, Control c, string? hint = null)
    {
        t.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 9, 8, 0), ForeColor = Color.FromArgb(51, 65, 85) });
        if (hint == null)
        {
            c.Margin = new Padding(0, 5, 0, 5);
            t.Controls.Add(c);
            return;
        }
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        c.Margin = new Padding(0, 5, 10, 5);
        f.Controls.Add(c);
        f.Controls.Add(new Label { Text = hint, AutoSize = true, ForeColor = Theme.Gray, Font = Theme.Ui(9), Margin = new Padding(0, 10, 0, 0) });
        t.Controls.Add(f);
    }

    /// <summary>หน้าเนื้อหา (เลื่อนได้) — พื้นเทาอ่อน ใส่การ์ดเรียงลงมา</summary>
    static Panel Page() => new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Back, Padding = new Padding(20, 6, 24, 20) };

    /// <summary>การ์ดสีขาว: แถบสีซ้าย + หัวข้อ + เนื้อหา (เรียงบนลงล่าง)</summary>
    static Panel Card(string title, params Control[] body)
    {
        var card = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.White, Padding = new Padding(20, 10, 20, 14) };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(226, 232, 240));
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            using var accent = new SolidBrush(Theme.Blue);
            e.Graphics.FillRectangle(accent, 0, 0, 4, card.Height);
        };
        for (var i = body.Length - 1; i >= 0; i--)
        {
            body[i].Dock = DockStyle.Top;
            card.Controls.Add(body[i]);
        }
        card.Controls.Add(new Label { Text = title, Dock = DockStyle.Top, Height = 34, Font = Theme.Ui(11.5f, FontStyle.Bold), ForeColor = Theme.Header });
        return card;
    }

    /// <summary>ข้อความเทาเล็ก (คำอธิบายในการ์ด)</summary>
    static Label Note(string text, int height) => new() { Text = text, Height = height, ForeColor = Theme.Gray, Font = Theme.Ui(9), Padding = new Padding(0, 6, 0, 0) };

    /// <summary>ห่อ control ขนาดคงที่ (เช่น checkbox) ให้ Dock Top ได้โดยไม่ยืด</summary>
    static Panel Wrap(Control c, int height)
    {
        var p = new Panel { Height = height, BackColor = Color.White };
        c.Location = new Point(0, 6);
        p.Controls.Add(c);
        return p;
    }

    /// <summary>ใส่การ์ดลงหน้าเรียงบนลงล่าง (เว้นระยะระหว่างการ์ด)</summary>
    static void Stack(Control parent, params Control[] items)
    {
        for (var i = items.Length - 1; i >= 0; i--)
        {
            parent.Controls.Add(items[i]);
            if (i > 0) parent.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 14, BackColor = Theme.Back });
        }
    }

    // ======================================================================
    // หน้า
    // ======================================================================

    Panel GeneralTab()
    {
        var p = Page();
        var f = Form2();
        Row(f, "Station ID", stationId, "ตัวเลขที่ Dashboard แสดงตอนลงทะเบียน (\"Station ID = 1\") — ใส่ชื่อเครื่องไม่ได้");
        Row(f, "ชื่อเครื่อง", stationName, "แสดงบนหัวจอ / Dashboard (Dashboard ใช้ชื่อนี้ตาม)");
        Row(f, "Line", stationLine, "Line ที่เครื่องนี้อยู่ — Dashboard จัดกลุ่มเครื่องตาม Line นี้");
        Row(f, "IP เครื่องนี้ (อัตโนมัติ)", myIp, "IP ของการ์ดที่ต่อ server — เปลี่ยน (DHCP) แล้ว Dashboard ตามเอง ไม่ต้องแก้ที่เว็บ");
        var store = Form2();
        var folder = new TextBox { Text = StationSettings.Folder, ReadOnly = true, Width = 420 };
        var open = new Button { Text = "เปิดโฟลเดอร์", AutoSize = true };
        open.Click += (_, _) => System.Diagnostics.Process.Start("explorer.exe", StationSettings.Folder);
        Row(store, "โฟลเดอร์ข้อมูล", folder);
        Row(store, "", open);
        Stack(p, Card("ข้อมูลเครื่อง", f),
            Card("ที่เก็บข้อมูลในเครื่อง", store, Note("settings.json · station.db (outbox / ผลเทส) · station.pfx (certificate) · logs (เก็บ 90 วัน)\nAPI key เข้ารหัสด้วย DPAPI — ย้ายไฟล์ไปเครื่องอื่นต้องใส่ key ใหม่", 46)));
        return p;
    }

    Panel ChromaTab()
    {
        var p = Page();
        var f = Form2();
        var test = Theme.FlatButton("🔌  ทดสอบการเชื่อมต่อ", Theme.BlueSoft, Theme.Blue, 10);
        test.Click += async (_, _) => await TestChromaAsync(test);
        Row(f, "IP เครื่อง Chroma", chromaHost, "เช่น 192.168.1.194");
        Row(f, "Port", chromaPort, "ปกติ 2101");
        Row(f, "", test);

        var sim = Form2();
        Row(sim, "", useSim);
        Row(sim, "Port เครื่องจำลอง", simPort, "127.0.0.1 (ไม่ชนกับเว็บเดิม 2101)");
        useSim.CheckedChanged += (_, _) => { simPort.Enabled = useSim.Checked; chromaHost.Enabled = chromaPort.Enabled = !useSim.Checked; };

        var adv = Form2();
        Row(adv, "รอคำตอบนานสุด (ms)", cmdTimeout, "เกิน = ถือว่าหลุด แล้วต่อใหม่ (มีผลตอนต่อครั้งถัดไป)");
        Row(adv, "อ่านค่าสดระหว่างเทสทุก (ms)", pollMs);
        Row(adv, "เวลาเทสนานสุด (วินาที)", maxRun, "เกิน = ส่ง STOP อัตโนมัติ");
        Row(adv, "เช็คสถานะตอนว่างทุก (ms)", heartbeatMs);
        Row(adv, "", readWaves);
        var clearUnsup = Theme.FlatButton($"🧹  ล้างรายการคำสั่งที่เครื่องไม่รองรับ ({Chroma19036Client.UnsupportedCount})", Theme.BlueSoft, Theme.Blue, 10);
        clearUnsup.Click += (_, _) =>
        {
            Chroma19036Client.ClearUnsupported();
            clearUnsup.Text = "🧹  ล้างแล้ว — อ่าน step ครั้งถัดไปจะลองถามทุกคำสั่งใหม่";
        };
        Row(adv, "คำสั่งที่ข้าม", clearUnsup, "ช่องที่ขึ้น \"เครื่องไม่ตอบ\" ทั้งที่ควรมี → กดปุ่มนี้");
        Stack(p, Card("การเชื่อมต่อเครื่องจริง", f), Card("ขั้นสูง", adv), Card("เครื่องจำลอง (สำหรับทดสอบโปรแกรม)", sim));
        return p;
    }

    Panel PlcTab()
    {
        var p = Page();
        series.Items.AddRange(new object[] { "DVP (M = 0x0800+n, D = 0x1000+n)", "AS / อื่น ๆ (กำหนด base เอง)" });
        series.SelectedIndexChanged += (_, _) =>
        {
            if (loadingSeries) return;
            if (series.SelectedIndex == 0)
            {
                coilBase.Value = 2048;
                regBase.Value = 4096;
            }
            coilBase.Enabled = regBase.Enabled = plcEditable && series.SelectedIndex != 0;
        };

        var f = Form2();
        var test = Theme.FlatButton("🔌  ทดสอบการเชื่อมต่อ (อ่านอย่างเดียว)", Theme.BlueSoft, Theme.Blue, 10);
        test.Click += async (_, _) => await TestPlcAsync(test);
        Row(f, "", usePlc);
        Row(f, "IP PLC", plcHost, "เช่น 192.168.1.10");
        Row(f, "Port (Modbus TCP)", plcPort, "ปกติ 502");
        Row(f, "Unit ID", unitId);
        Row(f, "รุ่น PLC", series);
        Row(f, "M base (coil)", coilBase, "M0 = address นี้");
        Row(f, "D base (register)", regBase, "D0 = address นี้");
        Row(f, "", test);

        var t = Form2();
        Row(t, "อ่านสัญญาณทุก (ms)", plcPoll);
        Row(t, "อ่าน OEE ทุก (ms)", oeePoll);
        Row(t, "รอเครื่อง RUNNING (ms)", startToRun, "เกิน = error 9004");
        Row(t, "รอ PLC reset Start (ms)", doneAck, "เกิน = error 9005");

        usePlc.CheckedChanged += (_, _) => UpdatePlcEnabled();
        useOee.CheckedChanged += (_, _) => UpdatePlcEnabled();
        foreach (var g in new[] { signalGrid, oeeGrid })
            g.CurrentCellDirtyStateChanged += (_, _) => { if (g.IsCurrentCellDirty) g.CommitEdit(DataGridViewDataErrorContexts.Commit); };

        var sigHost = new Panel { Height = 32 + 25 * Signals.Length };
        sigHost.Controls.Add(signalGrid);
        var oeeHost = new Panel { Height = 32 + 25 * OeeSignals.Length };
        oeeHost.Controls.Add(oeeGrid);

        plcLock.AutoSize = false;
        plcLock.Dock = DockStyle.Top;
        plcLock.Height = 40;
        plcLock.BackColor = Theme.RedSoft;
        plcLock.TextAlign = ContentAlignment.MiddleLeft;
        plcLock.Padding = new Padding(12, 0, 0, 0);

        Stack(p, plcLock, Card("การเชื่อมต่อ", f), Card("เวลา", t),
            Card("สัญญาณ Handshake", sigHost, Note("* = ต้องมี · M = coil · D = register 16 bit (on/off: ≠ 0 = on) · D32 = 2 register (low word ก่อน) · ไม่ติ๊ก \"ใช้\" = ไม่อ่าน / ไม่เขียน", 30)),
            Card("OEE", Wrap(useOee, 34), oeeHost));
        return p;
    }

    Panel ServerTab()
    {
        var p = Page();
        var api = Form2();
        var fp = new TextBox { Text = app.CertSha256, ReadOnly = true, Width = 520, Font = new Font("Consolas", 9) };
        var copy = new Button { Text = "คัดลอก fingerprint", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(app.CertSha256);
        Row(api, "Port HTTPS", httpsPort, "Dashboard เรียกเข้ามาที่ port นี้");
        Row(api, "Certificate SHA-256", fp);
        Row(api, "", copy);

        var srv = Form2();
        showKey.CheckedChanged += (_, _) => apiKey.UseSystemPasswordChar = !showKey.Checked;
        var keyRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        keyRow.Controls.Add(apiKey);
        keyRow.Controls.Add(showKey);
        showKey.Margin = new Padding(8, 8, 0, 0);
        Row(srv, "Server URL", serverUrl);
        Row(srv, "ส่งสถานะ / IP ทุก (นาที)", heartbeatMin, "1-30 นาที (IP เปลี่ยน / บันทึกค่าตั้ง = ส่งทันที)");
        Row(srv, "Server cert SHA-256", serverFp, "ว่างได้ — โปรแกรมดึงจาก server เอง (ตรวจลายเซ็นด้วย API key) และอัปเดตเองเมื่อ server เปลี่ยน cert");
        Row(srv, "API key", keyRow);
        var fetchFp = new Button { Text = "ดึง SHA-256 จาก server ตอนนี้", AutoSize = true };
        fetchFp.Click += async (_, _) =>
        {
            fetchFp.Enabled = false;
            try
            {
                var r = await app.Outbox.RefreshServerPinNowAsync();
                serverFp.Text = app.Settings.ServerCertSha256;
                MessageBox.Show(this, r + "\n\n(ใช้ Station ID / API key / Server URL ที่บันทึกไว้แล้ว — แก้ช่องเหล่านี้ให้กดบันทึกก่อน)", "Server cert SHA-256");
            }
            finally
            {
                fetchFp.Enabled = true;
            }
        };
        Row(srv, "", fetchFp);
        Stack(p, Card("HTTPS API ของเครื่องนี้ (Dashboard → Station)", api, Note("ให้ผู้ดูแลเทียบ fingerprint นี้กับที่ Dashboard แสดงตอนลงทะเบียนเครื่อง", 26)),
            Card("ส่งข้อมูลขึ้น server (Station → Dashboard)", srv,
                Note("Station ID + API key + Server URL ได้จากตอนเพิ่มเครื่องใน Dashboard\nAPI key ตัวเดียวใช้ทั้งรับคำสั่งจาก Dashboard และส่ง log ขึ้น server", 46)));
        return p;
    }

    // ======================================================================
    // โหลด / อ่านค่า
    // ======================================================================

    void LoadValues()
    {
        var s = app.Settings;
        stationId.Text = s.StationId;
        stationName.Text = s.Name;
        stationLine.Text = s.Line;
        myIp.Text = $"{app.LocalIp ?? "(หาไม่ได้)"} : {s.HttpsPort}";
        heartbeatMin.Value = Math.Clamp(s.HeartbeatMinutes, 1, 30);
        chromaHost.Text = s.ChromaHost;
        chromaPort.Value = Math.Clamp(s.ChromaPort, 1, 65535);
        useSim.Checked = s.UseSimulator;
        simPort.Value = Math.Clamp(s.SimulatorPort, 1, 65535);
        simPort.Enabled = s.UseSimulator;
        chromaHost.Enabled = chromaPort.Enabled = !s.UseSimulator;
        cmdTimeout.Value = Math.Clamp(s.Tester.CommandTimeoutMs, 300, 30000);
        pollMs.Value = Math.Clamp(s.Tester.PollIntervalMs, 100, 5000);
        maxRun.Value = Math.Clamp(s.Tester.MaxRunSeconds, 5, 3600);
        heartbeatMs.Value = Math.Clamp(s.Tester.HeartbeatMs, 500, 60000);
        readWaves.Checked = s.Tester.ReadIwtWaveforms;

        var c = s.Plc;
        usePlc.Checked = c.Enabled;
        plcHost.Text = c.Ip;
        plcPort.Value = Math.Clamp(c.Port, 1, 65535);
        unitId.Value = Math.Clamp(c.UnitId, 0, 255);
        loadingSeries = true;
        series.SelectedIndex = c.Series.Equals("DVP", StringComparison.OrdinalIgnoreCase) && c.MCoilBase == 2048 && c.DRegBase == 4096 ? 0 : 1;
        loadingSeries = false;
        coilBase.Value = Math.Clamp(c.MCoilBase, 0, 65535);
        regBase.Value = Math.Clamp(c.DRegBase, 0, 65535);
        plcPoll.Value = Math.Clamp(c.PollMs, 20, 5000);
        oeePoll.Value = Math.Clamp(c.OeePollMs, 200, 60000);
        startToRun.Value = Math.Clamp(c.Timeouts.StartToRunningMs, 500, 60000);
        doneAck.Value = Math.Clamp(c.Timeouts.DoneAckMs, 500, 600000);
        FillGrid(signalGrid, Signals, c);
        useOee.Checked = c.Oee != null;
        var withOee = Clone(c);
        withOee.Oee ??= new PlcOee();
        FillGrid(oeeGrid, OeeSignals, withOee);

        httpsPort.Value = Math.Clamp(s.HttpsPort, 1, 65535);
        serverUrl.Text = s.ServerUrl;
        serverFp.Text = s.ServerCertSha256;
        apiKey.Text = s.ApiKey;

        plcEditable = app.Mode == "Manual" && app.Idle;
        plcLock.Text = plcEditable ? "" : "🔒  แก้ค่า PLC ได้เฉพาะโหมด Manual และเครื่องว่าง (ตอนนี้ดูได้อย่างเดียว)";
        plcLock.Visible = !plcEditable;
        UpdatePlcEnabled();
    }

    static PlcConfig Clone(PlcConfig c) =>
        JsonSerializer.Deserialize<PlcConfig>(JsonSerializer.Serialize(c, StationSettings.JsonCompact), StationSettings.JsonCompact)!;

    void FillGrid(DataGridView g, SignalRow[] rows, PlcConfig c)
    {
        g.Rows.Clear();
        foreach (var r in rows)
        {
            var a = r.Get(c);
            var i = g.Rows.Add();
            var row = g.Rows[i];
            row.Tag = r;
            var types = (DataGridViewComboBoxCell)row.Cells["type"];
            types.Items.AddRange(r.Bit ? new object[] { "M", "D" } : new object[] { "D", "D32" });
            row.Cells["use"].Value = a != null;
            row.Cells["use"].ReadOnly = r.Required;
            row.Cells["label"].Value = r.Label + (r.Required ? "  *" : "");
            var type = a?.Type is { } t && types.Items.Contains(t) ? t : (string)types.Items[0];
            row.Cells["type"].Value = type;
            row.Cells["modbus"].Value = (BaseOf(type) + (a?.Addr ?? 0)).ToString();
        }
    }

    /// <summary>address Modbus ตัวแรกของชนิดนี้ (M → coil base, D / D32 → register base)</summary>
    int BaseOf(string type) => type == "M" ? (int)coilBase.Value : (int)regBase.Value;

    /// <summary>รับเลขฐานสิบ หรือฐานสิบหกแบบ 0x0864</summary>
    static bool TryParseModbus(string? s, out int value)
    {
        s = s?.Trim() ?? "";
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out value)
            : int.TryParse(s, out value);
    }

    void UpdatePlcEnabled()
    {
        var on = plcEditable && usePlc.Checked;
        foreach (var c in new Control[] { plcHost, plcPort, unitId, series, plcPoll, oeePoll, startToRun, doneAck, signalGrid, useOee })
            c.Enabled = on;
        coilBase.Enabled = regBase.Enabled = on && series.SelectedIndex != 0;
        oeeGrid.Enabled = on && useOee.Checked;
        usePlc.Enabled = plcEditable;
    }

    /// <summary>อ่านค่า PLC จากฟอร์ม (null = ข้อมูลในตารางผิด)</summary>
    PlcConfig? ReadPlc(out string? error)
    {
        error = null;
        var c = Clone(app.Settings.Plc);
        c.Ip = usePlc.Checked ? plcHost.Text.Trim() : "";
        c.Port = (int)plcPort.Value;
        c.UnitId = (int)unitId.Value;
        c.Series = series.SelectedIndex == 0 ? "DVP" : (app.Settings.Plc.Series.Equals("DVP", StringComparison.OrdinalIgnoreCase) ? "AS" : app.Settings.Plc.Series);
        c.MCoilBase = (int)coilBase.Value;
        c.DRegBase = (int)regBase.Value;
        c.PollMs = (int)plcPoll.Value;
        c.OeePollMs = (int)oeePoll.Value;
        c.Timeouts = new PlcTimeouts { StartToRunningMs = (int)startToRun.Value, DoneAckMs = (int)doneAck.Value };
        if (!ReadGrid(signalGrid, c, out error)) return null;
        if (useOee.Checked)
        {
            c.Oee ??= new PlcOee();
            if (!ReadGrid(oeeGrid, c, out error)) return null;
        }
        else c.Oee = null;
        return c;
    }

    bool ReadGrid(DataGridView g, PlcConfig c, out string? error)
    {
        error = null;
        foreach (DataGridViewRow row in g.Rows)
        {
            var r = (SignalRow)row.Tag!;
            if (row.Cells["use"].Value is not true)
            {
                r.Set(c, null);
                continue;
            }
            var type = row.Cells["type"].Value as string ?? "M";
            var b = BaseOf(type);
            var last = type == "D32" ? 65534 : 65535;
            if (!TryParseModbus(row.Cells["modbus"].Value?.ToString(), out var m) || m < b || m > last)
            {
                error = $"address Modbus ของ \"{r.Label}\" ต้องอยู่ระหว่าง {b}–{last} ({(type == "M" ? "M base" : "D base")} = {b})";
                return false;
            }
            r.Set(c, new PlcAddress(type, m - b));
        }
        return true;
    }

    // ======================================================================
    // ปุ่ม
    // ======================================================================

    async Task TestChromaAsync(Button b)
    {
        b.Enabled = false;
        try
        {
            var host = useSim.Checked ? "127.0.0.1" : chromaHost.Text.Trim();
            var port = useSim.Checked ? (int)simPort.Value : (int)chromaPort.Value;
            var msg = await app.TestChromaAsync(host, port);
            MessageBox.Show(this, msg, $"Chroma {host}:{port}", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "ต่อไม่ได้: " + e.Message, "Chroma", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            b.Enabled = true;
        }
    }

    async Task TestPlcAsync(Button b)
    {
        var c = ReadPlc(out var err);
        if (c == null)
        {
            MessageBox.Show(this, err, "PLC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!usePlc.Checked) c.Ip = plcHost.Text.Trim();
        b.Enabled = false;
        try
        {
            MessageBox.Show(this, await app.TestPlcAsync(c), "PLC", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "ต่อ / อ่านไม่ได้: " + e.Message, "PLC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            b.Enabled = true;
        }
    }

    async Task SaveAsync(Button save)
    {
        string Fail(string msg)
        {
            MessageBox.Show(this, msg, "บันทึกไม่ได้", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return msg;
        }

        var host = chromaHost.Text.Trim();
        if (!useSim.Checked && (host.Length == 0 || host.Length > 253 ||
            (!IPAddress.TryParse(host, out _) && !Regex.IsMatch(host, @"^[A-Za-z0-9]([A-Za-z0-9\-.]*[A-Za-z0-9])?$"))))
        {
            Fail("IP ของเครื่อง Chroma ไม่ถูกต้อง (เช่น 192.168.1.194)");
            return;
        }
        var sid = stationId.Text.Trim();
        if (sid.Length > 0 && !OutboxSender.IsStationIdValid(sid))
        {
            Fail("Station ID ต้องเป็นตัวเลขที่ Dashboard ให้ตอนลงทะเบียนเครื่อง (เช่น 1) — ไม่ใช่ชื่อเครื่อง\nยังไม่ได้ลงทะเบียน = เว้นว่างไว้ก่อน");
            return;
        }
        var url = serverUrl.Text.Trim();
        if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http"))
        {
            Fail("Server URL ไม่ถูกต้อง (เช่น https://10.204.206.1:5173)");
            return;
        }
        if (usePlc.Checked && !IPAddress.TryParse(plcHost.Text.Trim(), out _))
        {
            Fail("IP ของ PLC ไม่ถูกต้อง (เช่น 192.168.1.10) — ไม่ใช้ PLC ให้เอาติ๊ก \"ใช้ PLC\" ออก");
            return;
        }

        PlcConfig? plc = null;
        if (plcEditable)
        {
            plc = ReadPlc(out var err);
            if (plc == null)
            {
                Fail(err!);
                return;
            }
            var errs = plc.Validate();
            if (errs.Count > 0)
            {
                Fail("ค่าตั้ง PLC ไม่ถูกต้อง:\n" + string.Join("\n", errs));
                return;
            }
            // ไม่ได้แก้ = ไม่ต้องต่อ PLC ใหม่
            if (JsonSerializer.Serialize(plc, StationSettings.JsonCompact) == JsonSerializer.Serialize(app.Settings.Plc, StationSettings.JsonCompact)) plc = null;
        }

        var key = apiKey.Text.Trim();
        save.Enabled = false;
        try
        {
            await app.ApplyLocalSettingsAsync(s =>
            {
                s.StationId = stationId.Text.Trim();
                s.Name = stationName.Text.Trim();
                s.Line = stationLine.Text.Trim();
                s.HeartbeatMinutes = (int)heartbeatMin.Value;
                if (!useSim.Checked)
                {
                    s.ChromaHost = host;
                    s.ChromaPort = (int)chromaPort.Value;
                }
                s.UseSimulator = useSim.Checked;
                s.SimulatorPort = (int)simPort.Value;
                // แก้ object เดิม (engine ใช้ตัวเดียวกัน — มีผลทันที / timeout มีผลตอนต่อครั้งถัดไป)
                s.Tester.CommandTimeoutMs = (int)cmdTimeout.Value;
                s.Tester.PollIntervalMs = (int)pollMs.Value;
                s.Tester.MaxRunSeconds = (int)maxRun.Value;
                s.Tester.HeartbeatMs = (int)heartbeatMs.Value;
                s.Tester.ReadIwtWaveforms = readWaves.Checked;
                s.HttpsPort = (int)httpsPort.Value;
                s.ServerUrl = url;
                s.ServerCertSha256 = serverFp.Text.Trim();
            }, key != app.Settings.ApiKey ? key : null, plc);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception e)
        {
            Fail(e.Message);
        }
        finally
        {
            save.Enabled = true;
        }
    }
}
