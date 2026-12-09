namespace Chroma19036.Core.Runtime;

public sealed class TesterOptions
{
    /// <summary>IP / port เริ่มต้น (แก้ได้จากหน้า ตั้งค่า แล้วจำไว้)</summary>
    public string Host { get; set; } = "192.168.1.50";
    public int Port { get; set; } = 2101;
    public int CommandTimeoutMs { get; set; } = 2000;
    public int PollIntervalMs { get; set; } = 300;
    public int MaxRunSeconds { get; set; } = 120;
    public int HeartbeatMs { get; set; } = 2000;
    public bool ReadIwtWaveforms { get; set; } = true;
    /// <summary>
    /// กด START ที่ตัวเครื่องเอง → โปรแกรมตามอ่านค่าสด + ผลราย step แล้วบันทึกเป็นรอบเทส (Source = DEVICE)
    /// เห็นจาก heartbeat (SAF:STAT? ทุก HeartbeatMs) — เทสที่สั้นกว่า HeartbeatMs อาจไม่ทันเห็น
    /// </summary>
    public bool TrackDeviceRuns { get; set; } = true;
}
