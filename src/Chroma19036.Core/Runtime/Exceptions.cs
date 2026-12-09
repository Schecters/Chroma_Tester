namespace Chroma19036.Core.Runtime;

/// <summary>ข้อผิดพลาดที่แจ้งผู้ใช้ได้ตรง ๆ (HTTP 400)</summary>
public class UserException : Exception
{
    public UserException(string message) : base(message) { }
}

/// <summary>สถานะ / โหมดตอนนี้ไม่ให้ทำ (เช่น กำลังเทสอยู่) — เว็บเดิมตอบ 400, Station ตอบ 409</summary>
public sealed class StateConflictException : UserException
{
    public StateConflictException(string message) : base(message) { }
}

/// <summary>ยังไม่ได้ต่อเครื่อง (HTTP 503)</summary>
public sealed class NotConnectedException : Exception
{
    public NotConnectedException() : base("ยังไม่ได้เชื่อมต่อเครื่อง Chroma 19036") { }
}
