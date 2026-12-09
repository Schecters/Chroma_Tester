namespace Chroma19036.Station.UI;

/// <summary>สี / ฟอนต์ที่ใช้ร่วมกันทุกหน้าจอ</summary>
static class Theme
{
    public static readonly Color Green = Color.FromArgb(22, 163, 74);
    public static readonly Color GreenSoft = Color.FromArgb(220, 252, 231);
    public static readonly Color Red = Color.FromArgb(220, 38, 38);
    public static readonly Color RedSoft = Color.FromArgb(254, 226, 226);
    public static readonly Color Amber = Color.FromArgb(217, 119, 6);
    public static readonly Color AmberSoft = Color.FromArgb(254, 243, 199);
    public static readonly Color Gray = Color.FromArgb(107, 114, 128);
    public static readonly Color GraySoft = Color.FromArgb(243, 244, 246);
    public static readonly Color Blue = Color.FromArgb(37, 99, 235);
    public static readonly Color BlueSoft = Color.FromArgb(219, 234, 254);
    public static readonly Color Header = Color.FromArgb(30, 41, 59);
    public static readonly Color Back = Color.FromArgb(248, 250, 252);

    public static Font Ui(float size, FontStyle style = FontStyle.Regular) => new("Segoe UI", size, style);

    /// <summary>ปุ่มแบน มีสี</summary>
    public static Button FlatButton(string text, Color back, Color fore, float size = 11)
    {
        var b = new Button
        {
            Text = text, BackColor = back, ForeColor = fore, FlatStyle = FlatStyle.Flat, Font = Ui(size, FontStyle.Bold),
            AutoSize = true, Padding = new Padding(10, 4, 10, 4), Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }
}

public enum CardLevel { Ok, Warn, Bad, Off }

/// <summary>การ์ดสถานะ: หัวข้อ / สถานะตัวใหญ่ / รายละเอียด + แถบสีด้านซ้าย</summary>
sealed class StatusCard : Panel
{
    readonly Panel stripe = new() { Dock = DockStyle.Left, Width = 8 };
    readonly Label title = new() { Dock = DockStyle.Top, Height = 24, Font = Theme.Ui(10, FontStyle.Bold), ForeColor = Theme.Gray };
    readonly Label value = new() { Dock = DockStyle.Top, Height = 34, Font = Theme.Ui(16, FontStyle.Bold) };
    readonly Label detail = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Font = Theme.Ui(9), ForeColor = Color.FromArgb(55, 65, 81) };

    /// <summary>ลิงก์มุมขวาบน (เช่น "⚙ แก้ IP / port") — null = ไม่มี</summary>
    public event Action? LinkClicked;

    public StatusCard(string caption, string? link = null)
    {
        Dock = DockStyle.Fill;
        Margin = new Padding(4);
        Padding = new Padding(0);
        BackColor = Color.White;
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 8, 6) };
        title.Text = caption;
        body.Controls.Add(detail);
        body.Controls.Add(value);
        body.Controls.Add(title);
        if (link != null)
        {
            var l = new LinkLabel { Text = link, AutoSize = true, Font = Theme.Ui(9.5f, FontStyle.Bold), LinkBehavior = LinkBehavior.HoverUnderline, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            l.LinkClicked += (_, _) => LinkClicked?.Invoke();
            title.Controls.Add(l);
            title.Resize += (_, _) => l.Location = new Point(Math.Max(0, title.Width - l.Width - 2), 2);
        }
        Controls.Add(body);
        Controls.Add(stripe);
    }

    public void Set(CardLevel level, string status, string info)
    {
        var (c, soft) = level switch
        {
            CardLevel.Ok => (Theme.Green, Theme.GreenSoft),
            CardLevel.Warn => (Theme.Amber, Theme.AmberSoft),
            CardLevel.Bad => (Theme.Red, Theme.RedSoft),
            _ => (Theme.Gray, Theme.GraySoft),
        };
        stripe.BackColor = c;
        BackColor = soft;
        value.ForeColor = c;
        if (value.Text != status) value.Text = status;
        if (detail.Text != info) detail.Text = info;
    }
}

/// <summary>ช่องตัวเลขสรุป (ยอดวันนี้ ฯลฯ)</summary>
sealed class CountTile : Panel
{
    readonly Label caption = new() { Dock = DockStyle.Top, Height = 22, Font = Theme.Ui(9, FontStyle.Bold), ForeColor = Theme.Gray, TextAlign = ContentAlignment.MiddleCenter };
    readonly Label number = new() { Dock = DockStyle.Fill, Font = Theme.Ui(24, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter };

    public CountTile(string text, Color color)
    {
        Dock = DockStyle.Fill;
        Margin = new Padding(3);
        BackColor = Color.White;
        caption.Text = text;
        number.ForeColor = color;
        Controls.Add(number);
        Controls.Add(caption);
    }

    public string Caption
    {
        set { if (caption.Text != value) caption.Text = value; }
    }

    public int Value
    {
        set { var t = value.ToString(); if (number.Text != t) number.Text = t; }
    }
}
