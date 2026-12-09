using Chroma19036.Core.Protocol;
using Chroma19036.Core.Runtime;
using Chroma19036.Core.Transport;
using Chroma19036.Station.Api;
using Chroma19036.Station.Services;

namespace Chroma19036.Station.UI;

/// <summary>
/// หน้าจอหลักหน้าเครื่อง
///  - หัว: ชื่อเครื่อง / นาฬิกา / ปุ่มตั้งค่า / ต่อใหม่
///  - การ์ดสถานะ Chroma / PLC / Server / API · แถบเตือนสีเหลือง
///  - โหมด Manual / Auto (ปุ่มใหญ่) · memory · ผลล่าสุดตัวใหญ่ · ยอดวันนี้ / กะ · STOP แดงใหญ่ (+Esc)
///  - แท็บ Log สด / การเชื่อมต่อ (URL ของ API + fingerprint)
/// ปิดหน้าต่าง = ถามยืนยัน → SAF:STOP → ปิด
/// </summary>
public sealed class MainForm : Form
{
    readonly StationApp app;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 300 };

    readonly Label headerTitle = new() { AutoSize = true, Font = Theme.Ui(15, FontStyle.Bold), ForeColor = Color.White, Margin = new Padding(8, 10, 8, 0) };
    readonly Label headerClock = new() { AutoSize = true, Font = Theme.Ui(12), ForeColor = Color.FromArgb(203, 213, 225), Margin = new Padding(8, 12, 8, 0) };
    readonly StatusCard chromaCard = new("Chroma 19036", "⚙ แก้ IP / port"), plcCard = new("PLC (Delta)", "⚙ แก้ IP / port"),
        serverCard = new("Server (Dashboard)", "⚙ ตั้งค่า"), apiCard = new("HTTPS API", "⚙ ตั้งค่า");

    readonly Panel warningBar = new() { Dock = DockStyle.Top, Height = 40, BackColor = Theme.AmberSoft, Visible = false, Padding = new Padding(10, 0, 6, 0) };
    readonly Label warningText = new() { Dock = DockStyle.Fill, Font = Theme.Ui(10.5f, FontStyle.Bold), ForeColor = Color.FromArgb(146, 64, 14), TextAlign = ContentAlignment.MiddleLeft };

    readonly Button manualButton = new() { Text = "MANUAL", Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, Font = Theme.Ui(14, FontStyle.Bold), Margin = new Padding(0), Cursor = Cursors.Hand };
    readonly Button autoButton = new() { Text = "AUTO (PLC)", Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, Font = Theme.Ui(14, FontStyle.Bold), Margin = new Padding(0), Cursor = Cursors.Hand };
    readonly Label modeHint = new() { Dock = DockStyle.Fill, Font = Theme.Ui(9.5f), ForeColor = Theme.Gray, TextAlign = ContentAlignment.MiddleLeft };
    readonly Label memoryLabel = new() { Dock = DockStyle.Fill, Font = Theme.Ui(14, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };

    readonly Label resultLabel = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Ui(60, FontStyle.Bold), ForeColor = Color.White, BackColor = Theme.Gray, Text = "—" };
    readonly Label resultDetail = new() { Dock = DockStyle.Bottom, Height = 56, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Ui(12), ForeColor = Color.White, BackColor = Theme.Gray, AutoEllipsis = true };
    readonly CountTile todayTotal = new("วันนี้ ทั้งหมด", Color.FromArgb(30, 41, 59)), todayPass = new("วันนี้ PASS", Theme.Green), todayFail = new("วันนี้ FAIL", Theme.Red);
    readonly CountTile shiftTotal = new("กะ ทั้งหมด", Color.FromArgb(30, 41, 59)), shiftPass = new("กะ PASS", Theme.Green), shiftFail = new("กะ FAIL", Theme.Red);

    readonly Button startButton = new()
    {
        Text = "▶  START", Dock = DockStyle.Fill, BackColor = Theme.Green, ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
        Font = Theme.Ui(22, FontStyle.Bold), TabStop = false, Cursor = Cursors.Hand, Margin = new Padding(6, 4, 0, 6),
    };
    readonly Button stopButton = new()
    {
        Text = "STOP", Dock = DockStyle.Fill, BackColor = Theme.Red, ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
        Font = Theme.Ui(48, FontStyle.Bold), TabStop = false, Cursor = Cursors.Hand, Margin = new Padding(6, 0, 0, 0),
    };

    readonly ListBox logList = new() { Dock = DockStyle.Fill, Font = Theme.Ui(9.5f), HorizontalScrollbar = true, IntegralHeight = false, BorderStyle = BorderStyle.None };
    readonly CheckBox showTxRx = new() { Text = "แสดงคำสั่ง TX / RX", AutoSize = true, Margin = new Padding(6, 8, 6, 0) };
    readonly CheckBox autoScroll = new() { Text = "เลื่อนตามล่าสุด", AutoSize = true, Checked = true, Margin = new Padding(6, 8, 6, 0) };
    readonly TextBox connectionInfo = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, Font = Theme.Ui(10.5f), BorderStyle = BorderStyle.None, BackColor = Color.White, ScrollBars = ScrollBars.Vertical };
    readonly DataGridView stepGrid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = Color.White, BorderStyle = BorderStyle.None, Font = Theme.Ui(10.5f),
    };
    readonly Label stepGridTitle = new() { Dock = DockStyle.Top, Height = 30, Font = Theme.Ui(10.5f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0) };
    long shownRunId = -1;
    bool closeConfirmed;
    bool closing;
    string connectionInfoKey = "";

    public MainForm(StationApp app)
    {
        this.app = app;
        Text = $"Chroma Station {StationApp.Version}";
        Font = Theme.Ui(10);
        BackColor = Theme.Back;
        MinimumSize = new Size(1100, 760);
        Size = new Size(1280, 900);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        stopButton.FlatAppearance.BorderSize = 0;
        startButton.FlatAppearance.BorderSize = 0;
        startButton.Click += (_, _) => StartTest();
        manualButton.FlatAppearance.BorderSize = 0;
        autoButton.FlatAppearance.BorderSize = 0;
        Build();
        stopButton.Click += (_, _) => Stop();
        chromaCard.LinkClicked += () => OpenSettings(SettingsForm.TabChroma);
        plcCard.LinkClicked += () => OpenSettings(SettingsForm.TabPlc);
        serverCard.LinkClicked += () => OpenSettings(SettingsForm.TabServer);
        apiCard.LinkClicked += () => OpenSettings(SettingsForm.TabServer);
        manualButton.Click += (_, _) => SetMode("Manual");
        autoButton.Click += (_, _) => SetMode("Auto");
        timer.Tick += (_, _) => RefreshView();
        Shown += async (_, _) =>
        {
            RefreshView();
            await app.StartAsync();
            timer.Start();
        };
        FormClosing += OnFormClosing;
    }

    // ======================================================================
    // layout
    // ======================================================================

    void Build()
    {
        // ---- หัว ----
        var header = new TableLayoutPanel { Dock = DockStyle.Top, Height = 52, BackColor = Theme.Header, ColumnCount = 3, Padding = new Padding(6, 0, 6, 0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        var settings = Theme.FlatButton("⚙  ตั้งค่า (F2)", Color.FromArgb(51, 65, 85), Color.White);
        settings.Click += (_, _) => OpenSettings();
        var reconnect = Theme.FlatButton("⟳  ต่อเครื่องใหม่", Color.FromArgb(51, 65, 85), Color.White);
        reconnect.Click += (_, _) => Reconnect();
        buttons.Controls.AddRange(new Control[] { reconnect, settings });
        header.Controls.Add(headerTitle, 0, 0);
        header.Controls.Add(headerClock, 1, 0);
        header.Controls.Add(buttons, 2, 0);

        // ---- การ์ดสถานะ ----
        var cards = new TableLayoutPanel { Dock = DockStyle.Top, Height = 104, ColumnCount = 4, Padding = new Padding(6, 6, 6, 2) };
        for (var i = 0; i < 4; i++) cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        cards.Controls.Add(chromaCard, 0, 0);
        cards.Controls.Add(plcCard, 1, 0);
        cards.Controls.Add(serverCard, 2, 0);
        cards.Controls.Add(apiCard, 3, 0);

        // ---- แถบเตือน ----
        var clearWarn = Theme.FlatButton("รับทราบ", Theme.Amber, Color.White, 9.5f);
        clearWarn.Dock = DockStyle.Right;
        clearWarn.Click += (_, _) => app.Engine.ClearWarning();
        warningBar.Controls.Add(warningText);
        warningBar.Controls.Add(clearWarn);

        // ---- กลาง ----
        var middle = new TableLayoutPanel { Dock = DockStyle.Top, Height = 430, ColumnCount = 2, Padding = new Padding(10, 6, 10, 6) };
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 300));

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = new Padding(0) };
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));

        var modeRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(0, 0, 0, 4) };
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        modeHint.Padding = new Padding(10, 0, 0, 0);
        modeRow.Controls.Add(manualButton, 0, 0);
        modeRow.Controls.Add(autoButton, 1, 0);
        modeRow.Controls.Add(modeHint, 2, 0);

        var resultPanel = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        resultPanel.Controls.Add(resultLabel);
        resultPanel.Controls.Add(resultDetail);

        var counts = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, Margin = new Padding(0) };
        for (var i = 0; i < 6; i++) counts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 6));
        counts.Controls.AddRange(new Control[] { todayTotal, todayPass, todayFail, shiftTotal, shiftPass, shiftFail });

        left.Controls.Add(modeRow, 0, 0);
        left.Controls.Add(memoryLabel, 0, 1);
        left.Controls.Add(resultPanel, 0, 2);
        left.Controls.Add(counts, 0, 3);

        var stopPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, Margin = new Padding(0) };
        stopPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 0)); // (เดิมช่อง SN — เครื่องนี้ไม่ใช้ SN)
        stopPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        stopPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        stopPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        stopPanel.Controls.Add(startButton, 0, 1);
        stopPanel.Controls.Add(stopButton, 0, 2);
        stopPanel.Controls.Add(new Label
        {
            Text = "กด Esc ได้ทุกเวลา", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Red, Font = Theme.Ui(10, FontStyle.Bold),
        }, 0, 3);
        middle.Controls.Add(left, 0, 0);
        middle.Controls.Add(stopPanel, 1, 0);

        // ---- แท็บล่าง ----
        var tabs = new TabControl { Dock = DockStyle.Fill, Font = Theme.Ui(10), Padding = new Point(14, 5) };
        var logTab = new TabPage("Log สด") { BackColor = Color.White };
        var logBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, WrapContents = false };
        var clearLog = new Button { Text = "ล้างหน้าจอ", AutoSize = true };
        clearLog.Click += (_, _) => logList.Items.Clear();
        var folder = new Button { Text = "เปิดโฟลเดอร์ log", AutoSize = true };
        folder.Click += (_, _) => System.Diagnostics.Process.Start("explorer.exe", app.Log.Folder);
        logBar.Controls.AddRange(new Control[] { showTxRx, autoScroll, clearLog, folder });
        logTab.Controls.Add(logList);
        logTab.Controls.Add(logBar);

        var connTab = new TabPage("การเชื่อมต่อ / Certificate") { BackColor = Color.White, Padding = new Padding(8) };
        var connBar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38 };
        var copyFp = new Button { Text = "คัดลอก fingerprint", AutoSize = true };
        copyFp.Click += (_, _) => Clipboard.SetText(app.CertSha256);
        connBar.Controls.Add(copyFp);
        connTab.Controls.Add(connectionInfo);
        connTab.Controls.Add(connBar);
        var stepTab = new TabPage("ผลราย step (รอบล่าสุด)") { BackColor = Color.White };
        stepGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "step", HeaderText = "STEP", FillWeight = 8 });
        stepGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "mode", HeaderText = "โหมด", FillWeight = 10 });
        stepGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "outcome", HeaderText = "ผล", FillWeight = 10 });
        stepGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "mets", HeaderText = "ค่าที่วัดได้", FillWeight = 52 });
        stepGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "text", HeaderText = "รายละเอียด", FillWeight = 22 });
        stepGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "time", HeaderText = "เวลาเทส (s)", FillWeight = 10 });
        stepGrid.ColumnHeadersDefaultCellStyle.Font = Theme.Ui(10, FontStyle.Bold);
        stepGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        stepGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        stepGridTitle.Text = "ยังไม่มีผล — เริ่มเทสจากหน้าจอนี้ / Dashboard / PLC หรือกด START ที่ตัวเครื่องก็ได้";
        stepTab.Controls.Add(stepGrid);
        stepTab.Controls.Add(stepGridTitle);
        tabs.TabPages.Add(stepTab);
        tabs.TabPages.Add(logTab);
        tabs.TabPages.Add(connTab);
        tabs.SelectedIndex = 0;
        var bottom = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 10) };
        bottom.Controls.Add(tabs);

        // ลำดับ Dock: Fill ก่อน แล้ว Top จากล่างขึ้นบน
        Controls.Add(bottom);
        Controls.Add(middle);
        Controls.Add(warningBar);
        Controls.Add(cards);
        Controls.Add(header);
    }

    // ======================================================================
    // STOP / Esc / ปุ่ม
    // ======================================================================

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Stop();
            return true;
        }
        if (keyData == Keys.F2)
        {
            OpenSettings();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    async void Stop()
    {
        try
        {
            await app.StopAsync(Caller.Local);
        }
        catch (NotConnectedException)
        {
            app.Log.Error("STOP: ยังไม่ได้ต่อเครื่อง — จะส่ง STOP ทันทีที่ต่อได้ / ถ้าเครื่องจ่ายไฟอยู่ให้กด STOP ที่ตัวเครื่อง");
        }
        catch (Exception e)
        {
            app.Log.Error("STOP ไม่สำเร็จ: " + e.Message + " — กด STOP ที่ตัวเครื่อง");
        }
    }

    async void StartTest()
    {
        var e = app.Engine;
        var mem = app.Settings.MemoryNo > 0 ? $"Memory #{app.Settings.MemoryNo} {app.MemoryName}" : "โปรแกรมที่โหลดอยู่ในเครื่อง (ไม่ทราบเบอร์)";
        var ok = MessageBox.Show(this,
            string.Join(Environment.NewLine,
                "เริ่มเทส — เครื่องจะจ่ายไฟแรงสูง", "", mem, $"{e.StepMain} step", "",
                "ตรวจว่าชิ้นงานต่อเรียบร้อยและไม่มีคนสัมผัส fixture", "กด STOP / Esc ได้ตลอด"),
            "ยืนยันจ่ายไฟแรงสูง", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (ok != DialogResult.Yes) return;
        try
        {
            await app.StartLocalAsync(null);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "เริ่มเทสไม่ได้", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void SetMode(string mode)
    {
        if (mode == app.Mode) return;
        if (mode == "Auto" && MessageBox.Show(this,
                "เปลี่ยนเป็นโหมด AUTO?\n\nPLC จะสั่งเริ่มเทส (จ่ายไฟแรงสูง) ได้ทันทีที่ส่งสัญญาณ Start\nและ Dashboard จะแก้ค่า / สั่ง START ไม่ได้",
                "ยืนยันโหมด Auto", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            app.SetMode(mode, Caller.Local);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, e.Message, "เปลี่ยนโหมดไม่ได้", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RefreshView();
    }

    async void Reconnect()
    {
        try
        {
            await app.ReconnectAllAsync();
        }
        catch (Exception e)
        {
            MessageBox.Show(this, e.Message, "ต่อใหม่ไม่ได้", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void OpenSettings(int tab = 0)
    {
        using var f = new SettingsForm(app, tab);
        f.ShowDialog(this);
        RefreshView();
    }

    // ======================================================================
    // refresh
    // ======================================================================

    void RefreshView()
    {
        if (closing) return;
        var e = app.Engine;
        var s = app.Settings;

        headerTitle.Text = $"{(s.Name.Length > 0 ? s.Name : "Chroma Station")}{(s.Line.Length > 0 ? "   ·   " + s.Line : "")}   ·   ID {s.StationId}   ·   {app.CurrentIp ?? "-"}:{s.HttpsPort}";
        headerClock.Text = DateTime.Now.ToString("dd/MM/yyyy  HH:mm:ss");

        // ---- Chroma ----
        var target = $"{e.TargetHost}:{e.TargetPort}{(s.UseSimulator ? " (เครื่องจำลอง)" : "")}";
        if (e.Connected)
            chromaCard.Set(s.UseSimulator ? CardLevel.Warn : CardLevel.Ok, StateText(e.State), $"{target}\n{e.StepMain} step · FW {e.Idn?.Firmware}");
        else
            chromaCard.Set(CardLevel.Bad, "ไม่ได้เชื่อมต่อ", $"{target}\n{e.LastError ?? "กำลังต่อ…"}");

        // ---- PLC ----
        var plc = app.Plc;
        if (!s.Plc.Enabled) plcCard.Set(CardLevel.Off, "ไม่ใช้ PLC", "ตั้ง IP ของ PLC ได้ที่ ⚙ ตั้งค่า");
        else if (plc?.Connected == true)
        {
            var hs = plc.Handshake;
            var o = hs.Outputs;
            plcCard.Set(o.Error ? CardLevel.Warn : CardLevel.Ok, o.Error ? $"ERROR {o.FailCode}" : HandshakeText(hs.State),
                $"{s.Plc.Ip}:{s.Plc.Port} · HB {plc.Heartbeat}\nStart {B(hs.Start)}  Busy {B(o.Busy)}  Done {B(o.Done)}  Err {B(o.Error)}");
        }
        else plcCard.Set(CardLevel.Bad, "ไม่ได้เชื่อมต่อ", $"{s.Plc.Ip}:{s.Plc.Port}\n{plc?.LastError ?? "กำลังต่อ…"}");

        // ---- Server ----
        var configured = !string.IsNullOrWhiteSpace(s.ServerUrl) && s.ApiKey.Length > 0;
        if (!configured) serverCard.Set(CardLevel.Off, "ยังไม่ได้ตั้ง", $"ใส่ Server URL + API key ที่ ⚙ ตั้งค่า\nค้างส่ง {app.Outbox.Pending}");
        else if (app.Outbox.Online) serverCard.Set(app.Outbox.Pending > 0 ? CardLevel.Warn : CardLevel.Ok, "ออนไลน์", $"{s.ServerUrl}\nค้างส่ง {app.Outbox.Pending}");
        else serverCard.Set(CardLevel.Bad, "ติดต่อไม่ได้", $"ค้างส่ง {app.Outbox.Pending} (เก็บไว้ส่งทีหลัง)\n{app.Outbox.LastError ?? s.ServerUrl}");

        // ---- API ----
        if (!app.ApiRunning) apiCard.Set(CardLevel.Bad, "ปิด", app.ApiError ?? "");
        else if (s.ApiKey.Length == 0) apiCard.Set(CardLevel.Warn, "ยังไม่มี API key", $"port {s.HttpsPort} — Dashboard จะได้ 401");
        else apiCard.Set(CardLevel.Ok, "เปิดอยู่", $"https://<IP>:{s.HttpsPort}/api/v1\nDashboard ดูสดอยู่ {app.Hub.ClientCount}");

        // ---- เตือน ----
        var warn = e.Warning ?? (app.Mode == "Auto" && s.Plc.Enabled && plc?.Connected != true ? "โหมด Auto แต่ยังต่อ PLC ไม่ได้ — จะไม่เริ่มเทสใหม่" : null);
        warningBar.Visible = warn != null;
        if (warn != null && warningText.Text != "⚠  " + warn) warningText.Text = "⚠  " + warn;

        // ---- โหมด ----
        var idle = app.Idle;
        var auto = app.Mode == "Auto";
        StyleMode(manualButton, !auto, Theme.Blue, idle);
        StyleMode(autoButton, auto, Theme.Amber, idle);
        modeHint.Text = auto
            ? "PLC สั่งเริ่มเทส · Dashboard ดู / STOP ได้อย่างเดียว"
            : "Dashboard / หน้าจอนี้สั่งงาน · PLC สั่ง Start ไม่ได้ (error 9001)";
        if (!idle) modeHint.Text += " · สลับโหมดได้เมื่อเครื่องว่าง";

        var canStart = !auto && idle && e.Connected;
        startButton.Enabled = canStart;
        startButton.BackColor = canStart ? Theme.Green : Color.FromArgb(187, 247, 208);
        startButton.Text = auto ? "AUTO: PLC สั่ง" : e.Busy ? "กำลังทำงาน" : !e.Connected ? "ยังไม่ต่อเครื่อง" : "▶  START";

        memoryLabel.Text = s.MemoryNo > 0
            ? $"Memory #{s.MemoryNo}   {app.MemoryName}   ({e.StepMain} step)"
            : $"Memory: ไม่ทราบเบอร์ (โหลดจากหน้าเครื่อง)   ({e.StepMain} step)";

        // ---- ผล ----
        var run = e.CurrentRun;
        if (run != null)
        {
            SetResult(run.StopRequested ? "กำลังหยุด…" : run.Kind == "TEST" ? "กำลังเทส" : "กำลังทำงาน", Theme.Blue, 44);
            var lv = e.Live;
            resultDetail.Text = run.Kind == "TEST"
                ? $"{SourceText(run.Source)}" +
                  (lv != null ? $" · STEP {lv.Step} {lv.Mode}  " + string.Join("   ", lv.Mets.Select(m => $"{m.Label} {m.Raw} {m.Unit}")) : "")
                : run.Label;
        }
        else if (app.LastRun is { } last)
        {
            SetResult(last.Result, last.Result switch { "PASS" => Theme.Green, "FAIL" => Theme.Red, "ABORT" => Theme.Amber, _ => Theme.Gray }, 60);
            resultDetail.Text = $"{last.At[11..]} · {SourceText(last.Source)}" +
                                (last.FailStep > 0 ? $" · FAIL ที่ STEP {last.FailStep} ({last.FailCode} {last.FailText})" : "") +
                                (last.Reason != null && last.Result is not ("PASS" or "FAIL") ? " · " + last.Reason : "");
        }
        else
        {
            SetResult("พร้อม", Theme.Gray, 44);
            resultDetail.Text = "ยังไม่มีผลเทสตั้งแต่เปิดโปรแกรม";
        }

        // ---- ยอด ----
        var (today, shift, shiftName) = app.Counts();
        todayTotal.Value = today.Total;
        todayPass.Value = today.Pass;
        todayFail.Value = today.Fail;
        shiftTotal.Caption = $"กะ{shiftName} ทั้งหมด";
        shiftPass.Caption = $"กะ{shiftName} PASS";
        shiftFail.Caption = $"กะ{shiftName} FAIL";
        shiftTotal.Value = shift.Total;
        shiftPass.Value = shift.Pass;
        shiftFail.Value = shift.Fail;

        RefreshStepGrid();
        RefreshConnectionInfo();
        RefreshLog();
    }

    /// <summary>ตารางผลราย step ของรอบล่าสุด — สร้างใหม่เฉพาะตอนมีรอบใหม่จบ</summary>
    void RefreshStepGrid()
    {
        if (app.LastRun is not { } last || last.RunId == shownRunId) return;
        shownRunId = last.RunId;
        stepGridTitle.Text = $"run {last.RunId} · {last.At} · {SourceText(last.Source)} · " +
                             $"Memory #{last.MemoryNo} · ผลรวม {last.Result}{(last.Reason != null && last.Result is not ("PASS" or "FAIL") ? " — " + last.Reason : "")}";
        stepGrid.SuspendLayout();
        stepGrid.Rows.Clear();
        foreach (var s in last.Steps)
        {
            // 9.91E37 = ไม่มีค่า (ข้าม) · 9.9E37 = เกินช่วง · ตัวเลขแสดงแบบ 1.5k / 2.5M
            var mets = string.Join("    ", s.Mets.Where(m => !string.IsNullOrWhiteSpace(m.Raw) && !Scpi.IsOff(m.Raw))
                .Select(m => $"{m.Label} = {MetText(m.Raw)}{(string.IsNullOrEmpty(m.Unit) ? "" : " " + m.Unit)}"));
            var i = stepGrid.Rows.Add(s.Index, s.Mode, OutcomeText(s.Outcome), mets, s.Text, s.TestTime?.ToString("0.###") ?? "");
            var color = s.Outcome switch
            {
                StepOutcome.Pass => Theme.Green,
                StepOutcome.Fail => Theme.Red,
                StepOutcome.Aborted => Theme.Amber,
                _ => Theme.Gray,
            };
            var cell = stepGrid.Rows[i].Cells["outcome"];
            cell.Style.ForeColor = color;
            cell.Style.Font = Theme.Ui(10.5f, FontStyle.Bold);
        }
        stepGrid.ResumeLayout();
    }

    static string MetText(string raw) =>
        Scpi.IsInf(raw) ? "เกินช่วง" : Scpi.TryNum(raw, out var v) ? Scpi.FormatEng(v) : raw.Trim();

    static string OutcomeText(StepOutcome o) => o switch
    {
        StepOutcome.Pass => "PASS",
        StepOutcome.Fail => "FAIL",
        StepOutcome.Aborted => "ABORT",
        StepOutcome.Skip => "SKIP",
        _ => "ไม่ครบ",
    };

    static string B(bool v) => v ? "1" : "0";

    static string StateText(TesterState s) => s switch
    {
        TesterState.Idle => "พร้อม",
        TesterState.Starting => "กำลังเริ่ม",
        TesterState.Running => "กำลังเทส",
        TesterState.Collecting => "อ่านผล",
        TesterState.Operation => "กำลังทำงาน",
        TesterState.Connecting => "กำลังต่อ",
        _ => s.ToString(),
    };

    static string HandshakeText(Core.Plc.HandshakeState s) => s switch
    {
        Core.Plc.HandshakeState.Idle => "พร้อม",
        Core.Plc.HandshakeState.Starting => "กำลังเริ่ม",
        Core.Plc.HandshakeState.Running => "กำลังเทส",
        Core.Plc.HandshakeState.WaitAck => "รอ PLC รับผล",
        Core.Plc.HandshakeState.Rejected => "ปฏิเสธ Start",
        _ => s.ToString(),
    };

    static string SourceText(string source) => source switch
    {
        "PLC" => "สั่งจาก PLC",
        "WEB" => "สั่งจาก Dashboard",
        "DEVICE" => "กด START ที่ตัวเครื่อง",
        _ => "สั่งจากหน้าจอนี้",
    };

    void SetResult(string text, Color color, float size)
    {
        if (resultLabel.Text != text) resultLabel.Text = text;
        resultLabel.BackColor = color;
        resultDetail.BackColor = ControlPaint.Dark(color, 0.05f);
        if (Math.Abs(resultLabel.Font.Size - size) > 0.1) resultLabel.Font = Theme.Ui(size, FontStyle.Bold);
    }

    static void StyleMode(Button b, bool selected, Color color, bool enabled)
    {
        b.BackColor = selected ? color : Color.White;
        b.ForeColor = selected ? Color.White : enabled ? Color.FromArgb(55, 65, 81) : Color.Silver;
        b.Enabled = selected || enabled;
        b.Cursor = selected || !enabled ? Cursors.Default : Cursors.Hand;
    }

    void RefreshConnectionInfo()
    {
        var s = app.Settings;
        var ips = CertificateStore.LocalIPv4().Select(i => i.ToString()).ToList();
        var key = string.Join(",", ips) + s.HttpsPort + s.StationId + s.ServerUrl;
        if (key == connectionInfoKey) return;
        connectionInfoKey = key;
        connectionInfo.Text = string.Join("\r\n", new[]
        {
            "ค่าที่ใช้ลงทะเบียนเครื่องใน Automation Dashboard",
            "",
            $"Station ID:   {s.StationId}",
            $"Port HTTPS:   {s.HttpsPort}",
            "URL ของคอมนี้:   " + (ips.Count == 0 ? "(ไม่พบ IP)" : string.Join("     ", ips.Select(i => $"https://{i}:{s.HttpsPort}/api/v1"))),
            $"Certificate SHA-256:   {app.CertSha256}",
            "",
            $"Server URL:   {(s.ServerUrl.Length > 0 ? s.ServerUrl : "(ยังไม่ได้ตั้ง)")}",
            $"ข้อมูลในเครื่อง:   {StationSettings.Folder}",
        });
    }

    void RefreshLog()
    {
        var added = false;
        var tx = showTxRx.Checked;
        logList.BeginUpdate();
        for (var i = 0; i < 500 && app.Log.Live.TryDequeue(out var line); i++)
        {
            if (!tx && line.Dir is LogDir.Tx or LogDir.Rx) continue;
            logList.Items.Add(line.ToString());
            added = true;
        }
        while (logList.Items.Count > 1500) logList.Items.RemoveAt(0);
        logList.EndUpdate();
        if (added && autoScroll.Checked) logList.TopIndex = Math.Max(0, logList.Items.Count - 1);
    }

    // ======================================================================
    // ปิดหน้าต่าง
    // ======================================================================

    async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (closeConfirmed) return;
        e.Cancel = true;
        if (closing) return;
        var system = e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing;
        if (!system)
        {
            var busy = app.Engine.Busy ? "\n\nเครื่องกำลังเทส / ทำงานอยู่ — จะส่ง STOP ก่อนปิด" : "";
            var ok = MessageBox.Show(this, "ปิด Chroma Station?\nโปรแกรมจะส่ง SAF:STOP ให้เครื่องก่อนปิด และ Dashboard / PLC จะสั่งงานไม่ได้" + busy,
                "ยืนยันปิดโปรแกรม", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (ok != DialogResult.Yes) return;
        }
        closing = true;
        timer.Stop();
        Enabled = false;
        Text = "กำลังปิด — ส่ง SAF:STOP…";
        try
        {
            await app.ShutdownAsync();
        }
        catch
        {
            // ปิดต่อ
        }
        closeConfirmed = true;
        Close();
    }
}
