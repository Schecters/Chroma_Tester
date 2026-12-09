using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Chroma19036.Core.Transport;

namespace Chroma19036.Station.Services;

public sealed record LogLine(DateTimeOffset At, LogDir Dir, string Text, double? ElapsedMs)
{
    public override string ToString() =>
        $"{At:HH:mm:ss.fff} {Dir.ToString().ToUpperInvariant(),-7} {Text}{(ElapsedMs is { } ms ? $"  ({ms:0} ms)" : "")}";
}

/// <summary>
/// log ละเอียด (TX / RX / เหตุการณ์) เก็บในเครื่องเท่านั้น: ไฟล์รายวัน logs\station-YYYYMMDD.log เก็บ 90 วัน
/// + ส่งต่อให้หน้าจอแสดงสด (ไม่ส่งขึ้น server)
/// </summary>
public sealed class StationLog : IAsyncDisposable
{
    const int RetentionDays = 90;
    readonly Channel<LogLine> queue = Channel.CreateUnbounded<LogLine>();
    readonly Task writer;

    public StationLog(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        writer = Task.Run(WriteLoopAsync);
    }

    public string Folder { get; }

    /// <summary>บรรทัดล่าสุดให้หน้าจอดึงไปแสดง (ไม่เกิน 2000)</summary>
    public ConcurrentQueue<LogLine> Live { get; } = new();

    public void Write(LogDir dir, string text, double? elapsedMs)
    {
        var line = new LogLine(DateTimeOffset.Now, dir, text, elapsedMs);
        queue.Writer.TryWrite(line);
        Live.Enqueue(line);
        while (Live.Count > 2000) Live.TryDequeue(out _);
    }

    public void Info(string text) => Write(LogDir.Info, text, null);
    public void Error(string text) => Write(LogDir.Error, text, null);

    async Task WriteLoopAsync()
    {
        Cleanup();
        var lastCleanup = DateTime.Now;
        var batch = new List<LogLine>();
        while (await queue.Reader.WaitToReadAsync())
        {
            await Task.Delay(300);
            batch.Clear();
            while (queue.Reader.TryRead(out var l)) batch.Add(l);
            Flush(batch);
            if ((DateTime.Now - lastCleanup).TotalHours >= 6)
            {
                Cleanup();
                lastCleanup = DateTime.Now;
            }
        }
    }

    void Flush(List<LogLine> batch)
    {
        try
        {
            foreach (var g in batch.GroupBy(b => b.At.ToString("yyyyMMdd")))
            {
                var sb = new StringBuilder();
                foreach (var e in g) sb.Append(e.At.ToString("yyyy-MM-dd ")).AppendLine(e.ToString());
                File.AppendAllText(Path.Combine(Folder, $"station-{g.Key}.log"), sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // ดิสก์เต็ม / ไฟล์ถูกล็อก — ไม่ให้ log ทำให้โปรแกรมล้ม
        }
    }

    void Cleanup()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var f in Directory.GetFiles(Folder, "station-*.log"))
                if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
        }
        catch
        {
            // ลองใหม่รอบหน้า
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        try { await writer.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
    }
}
