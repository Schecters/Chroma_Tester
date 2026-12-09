using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace Chroma19036.Core.Transport;

public enum LogDir { Tx, Rx, Timeout, Error, Info }

/// <summary>ตัวรับ log ทุกคำสั่ง / คำตอบ</summary>
public delegate void ScpiLogHandler(LogDir dir, string text, double? elapsedMs);

public sealed class ScpiTimeoutException : Exception
{
    public ScpiTimeoutException(string cmd, int ms) : base($"เครื่องไม่ตอบภายใน {ms} ms: {cmd}") { }
}

public sealed class ScpiConnectionException : Exception
{
    public ScpiConnectionException(string message) : base(message) { }
}

/// <summary>
/// คุยกับเครื่องผ่าน TCP (คู่มือ 7.4): ส่งคำสั่ง + LF / คำตอบจบด้วย LF / ยาวไม่เกิน 8192 ตัวอักษร
/// ใช้ได้ทีละคำสั่ง (คนเรียกต้องเข้าคิวเอง) — เครื่องไม่ตอบทันเวลา = ปิด socket ทิ้ง
/// กันคำตอบเก่ามาปนกับคำสั่งถัดไป
/// </summary>
public sealed class TcpScpiTransport : IAsyncDisposable
{
    public const int MaxCommandLength = 8190;

    readonly ScpiLogHandler? log;
    readonly byte[] buf = new byte[16384];
    readonly List<byte> pending = new();
    TcpClient? client;
    NetworkStream? stream;

    public TcpScpiTransport(string host, int port, int timeoutMs, ScpiLogHandler? log)
    {
        Host = host;
        Port = port;
        TimeoutMs = timeoutMs;
        this.log = log;
    }

    /// <summary>เขียนข้อความ INFO ลง log เดียวกับ TX/RX</summary>
    public void LogInfo(string text) => log?.Invoke(LogDir.Info, text, null);

    public string Host { get; }
    public int Port { get; }
    public int TimeoutMs { get; }
    public bool Connected => stream != null && client?.Connected == true;

    public async Task ConnectAsync(CancellationToken ct)
    {
        Close();
        var c = new TcpClient { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Max(TimeoutMs, 3000));
        try
        {
            await c.ConnectAsync(Host, Port, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            c.Dispose();
            throw new ScpiConnectionException($"ต่อ {Host}:{Port} ไม่ทันเวลา");
        }
        catch (SocketException e)
        {
            c.Dispose();
            throw new ScpiConnectionException($"ต่อ {Host}:{Port} ไม่ได้: {e.Message}");
        }
        c.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        client = c;
        stream = c.GetStream();
        pending.Clear();
        log?.Invoke(LogDir.Info, $"เชื่อมต่อ {Host}:{Port} แล้ว", null);
    }

    public async Task WriteAsync(string cmd, CancellationToken ct)
    {
        if (stream == null) throw new ScpiConnectionException("ยังไม่ได้เชื่อมต่อเครื่อง");
        if (cmd.Contains('\n') || cmd.Contains('\r')) throw new ArgumentException("คำสั่งห้ามมีการขึ้นบรรทัดใหม่");
        if (cmd.Length > MaxCommandLength) throw new ArgumentException($"คำสั่งยาวเกิน {MaxCommandLength} ตัวอักษร");

        // คำตอบค้างจากคำสั่งก่อน = ทิ้ง (ไม่ให้ไปเป็นคำตอบของคำสั่งนี้)
        if (pending.Count > 0 || stream.DataAvailable)
        {
            await DrainStaleAsync();
        }

        log?.Invoke(LogDir.Tx, cmd, null);
        var bytes = Encoding.ASCII.GetBytes(cmd + "\n");
        try
        {
            await stream.WriteAsync(bytes, ct);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            Break("ส่งคำสั่งไม่ได้: " + e.Message);
            throw new ScpiConnectionException("ส่งคำสั่งไม่ได้ (การเชื่อมต่อหลุด)");
        }
    }

    public async Task<string> QueryAsync(string cmd, CancellationToken ct, int? timeoutMs = null)
    {
        await WriteAsync(cmd, ct);
        var sw = Stopwatch.StartNew();
        var ms = timeoutMs ?? TimeoutMs;
        var line = await ReadLineAsync(ms, cmd, ct);
        log?.Invoke(LogDir.Rx, line, sw.Elapsed.TotalMilliseconds);
        return line;
    }

    async Task DrainStaleAsync()
    {
        try
        {
            while (stream!.DataAvailable)
            {
                var n = await stream.ReadAsync(buf);
                if (n <= 0) break;
                pending.AddRange(buf.AsSpan(0, n).ToArray());
            }
        }
        catch
        {
            // ถ้าอ่านไม่ได้ ให้ไปเจอ error ตอนส่งคำสั่งจริง
        }
        if (pending.Count > 0)
        {
            log?.Invoke(LogDir.Info, "ทิ้งคำตอบค้าง: " + Encoding.Latin1.GetString(pending.ToArray()).Trim(), null);
            pending.Clear();
        }
    }

    async Task<string> ReadLineAsync(int ms, string cmd, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ms);
        while (true)
        {
            var idx = pending.IndexOf((byte)'\n');
            if (idx >= 0)
            {
                var line = Encoding.Latin1.GetString(pending.GetRange(0, idx).ToArray()).TrimEnd('\r');
                pending.RemoveRange(0, idx + 1);
                return line;
            }
            int n;
            try
            {
                n = await stream!.ReadAsync(buf, cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log?.Invoke(LogDir.Timeout, $"ไม่ตอบภายใน {ms} ms: {cmd}", ms);
                Break("timeout");
                throw new ScpiTimeoutException(cmd, ms);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or NullReferenceException)
            {
                Break("อ่านคำตอบไม่ได้: " + e.Message);
                throw new ScpiConnectionException("การเชื่อมต่อหลุดระหว่างรอคำตอบ");
            }
            if (n == 0)
            {
                Break("เครื่องปิดการเชื่อมต่อ");
                throw new ScpiConnectionException("เครื่องปิดการเชื่อมต่อ");
            }
            pending.AddRange(buf.AsSpan(0, n).ToArray());
            if (pending.Count > 1_000_000)
            {
                Break("คำตอบยาวผิดปกติ");
                throw new ScpiConnectionException("คำตอบยาวผิดปกติ (ไม่มี LF)");
            }
        }
    }

    void Break(string reason)
    {
        if (client == null) return;
        log?.Invoke(LogDir.Error, "ปิดการเชื่อมต่อ: " + reason, null);
        Close();
    }

    public void Close()
    {
        try { stream?.Dispose(); } catch { }
        try { client?.Dispose(); } catch { }
        stream = null;
        client = null;
        pending.Clear();
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }
}
