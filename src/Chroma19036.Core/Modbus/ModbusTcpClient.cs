using System.Buffers.Binary;
using System.Net.Sockets;

namespace Chroma19036.Core.Modbus;

public class ModbusException : Exception
{
    public ModbusException(string message) : base(message) { }
}

/// <summary>PLC ตอบ exception (ผิด address / function ไม่รองรับ ฯลฯ) — การเชื่อมต่อยังใช้ได้</summary>
public sealed class ModbusDeviceException : ModbusException
{
    public ModbusDeviceException(byte function, byte code)
        : base($"PLC ตอบ exception {code} ({Describe(code)}) ของ FC{function:00}")
    {
        Function = function;
        Code = code;
    }

    public byte Function { get; }
    public byte Code { get; }

    static string Describe(byte code) => code switch
    {
        1 => "function ไม่รองรับ",
        2 => "address ไม่มี",
        3 => "ค่าผิด",
        4 => "PLC ผิดพลาด",
        6 => "PLC ไม่ว่าง",
        _ => "ไม่รู้จัก",
    };
}

/// <summary>หลุด / timeout / คำตอบผิดรูป — socket ถูกปิดแล้ว ต้องต่อใหม่</summary>
public sealed class ModbusConnectionException : ModbusException
{
    public ModbusConnectionException(string message) : base(message) { }
}

/// <summary>
/// Modbus TCP client (FC01 / 03 / 05 / 06 / 15 / 16) — ทีละ request (มี lock ในตัว)
/// timeout / คำตอบผิดรูป = ปิด socket ทิ้ง (กันคำตอบเก่ามาปน) แล้วให้ผู้เรียกต่อใหม่
/// </summary>
public sealed class ModbusTcpClient : IAsyncDisposable
{
    readonly SemaphoreSlim gate = new(1, 1);
    TcpClient? client;
    NetworkStream? stream;
    ushort transactionId;

    public ModbusTcpClient(string host, int port, byte unitId, int timeoutMs = 1000)
    {
        Host = host;
        Port = port;
        UnitId = unitId;
        TimeoutMs = timeoutMs;
    }

    public string Host { get; }
    public int Port { get; }
    public byte UnitId { get; }
    public int TimeoutMs { get; }
    public bool Connected => stream != null;

    public async Task ConnectAsync(CancellationToken ct)
    {
        Close();
        var c = new TcpClient { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Max(TimeoutMs, 2000));
        try
        {
            await c.ConnectAsync(Host, Port, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            c.Dispose();
            throw new ModbusConnectionException($"ต่อ PLC {Host}:{Port} ไม่ทันเวลา");
        }
        catch (SocketException e)
        {
            c.Dispose();
            throw new ModbusConnectionException($"ต่อ PLC {Host}:{Port} ไม่ได้: {e.Message}");
        }
        c.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        client = c;
        stream = c.GetStream();
    }

    public void Close()
    {
        try { stream?.Dispose(); } catch { }
        try { client?.Dispose(); } catch { }
        stream = null;
        client = null;
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    // ======================================================================
    // functions
    // ======================================================================

    /// <summary>FC01 Read Coils</summary>
    public async Task<bool[]> ReadCoilsAsync(ushort address, ushort count, CancellationToken ct)
    {
        if (count is < 1 or > 2000) throw new ArgumentOutOfRangeException(nameof(count));
        var pdu = new byte[5];
        pdu[0] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), count);
        var r = await RequestAsync(pdu, ct);
        var bytes = (count + 7) / 8;
        if (r.Length < 2 || r[1] != bytes || r.Length < 2 + bytes) throw Malformed("FC01");
        var result = new bool[count];
        for (var i = 0; i < count; i++) result[i] = (r[2 + i / 8] & (1 << (i % 8))) != 0;
        return result;
    }

    /// <summary>FC03 Read Holding Registers</summary>
    public async Task<ushort[]> ReadHoldingRegistersAsync(ushort address, ushort count, CancellationToken ct)
    {
        if (count is < 1 or > 125) throw new ArgumentOutOfRangeException(nameof(count));
        var pdu = new byte[5];
        pdu[0] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), count);
        var r = await RequestAsync(pdu, ct);
        if (r.Length < 2 || r[1] != count * 2 || r.Length < 2 + count * 2) throw Malformed("FC03");
        var result = new ushort[count];
        for (var i = 0; i < count; i++) result[i] = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(2 + i * 2));
        return result;
    }

    /// <summary>FC05 Write Single Coil</summary>
    public async Task WriteSingleCoilAsync(ushort address, bool value, CancellationToken ct)
    {
        var pdu = new byte[5];
        pdu[0] = 0x05;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), value ? (ushort)0xFF00 : (ushort)0x0000);
        var r = await RequestAsync(pdu, ct);
        if (r.Length < 5 || !r.AsSpan(0, 5).SequenceEqual(pdu)) throw Malformed("FC05");
    }

    /// <summary>FC06 Write Single Register</summary>
    public async Task WriteSingleRegisterAsync(ushort address, ushort value, CancellationToken ct)
    {
        var pdu = new byte[5];
        pdu[0] = 0x06;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), value);
        var r = await RequestAsync(pdu, ct);
        if (r.Length < 5 || !r.AsSpan(0, 5).SequenceEqual(pdu)) throw Malformed("FC06");
    }

    /// <summary>FC15 Write Multiple Coils</summary>
    public async Task WriteMultipleCoilsAsync(ushort address, IReadOnlyList<bool> values, CancellationToken ct)
    {
        if (values.Count is < 1 or > 1968) throw new ArgumentOutOfRangeException(nameof(values));
        var bytes = (values.Count + 7) / 8;
        var pdu = new byte[6 + bytes];
        pdu[0] = 0x0F;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)values.Count);
        pdu[5] = (byte)bytes;
        for (var i = 0; i < values.Count; i++)
            if (values[i]) pdu[6 + i / 8] |= (byte)(1 << (i % 8));
        var r = await RequestAsync(pdu, ct);
        if (r.Length < 5 || !r.AsSpan(0, 5).SequenceEqual(pdu.AsSpan(0, 5))) throw Malformed("FC15");
    }

    /// <summary>FC16 Write Multiple Registers</summary>
    public async Task WriteMultipleRegistersAsync(ushort address, IReadOnlyList<ushort> values, CancellationToken ct)
    {
        if (values.Count is < 1 or > 123) throw new ArgumentOutOfRangeException(nameof(values));
        var pdu = new byte[6 + values.Count * 2];
        pdu[0] = 0x10;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)values.Count);
        pdu[5] = (byte)(values.Count * 2);
        for (var i = 0; i < values.Count; i++) BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + i * 2), values[i]);
        var r = await RequestAsync(pdu, ct);
        if (r.Length < 5 || !r.AsSpan(0, 5).SequenceEqual(pdu.AsSpan(0, 5))) throw Malformed("FC16");
    }

    // ======================================================================
    // frame
    // ======================================================================

    ModbusConnectionException Malformed(string fc)
    {
        Close();
        return new ModbusConnectionException($"คำตอบ {fc} จาก PLC ผิดรูป");
    }

    async Task<byte[]> RequestAsync(byte[] pdu, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var s = stream ?? throw new ModbusConnectionException("ยังไม่ได้เชื่อมต่อ PLC");
            var id = ++transactionId;
            var frame = new byte[7 + pdu.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0), id);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(pdu.Length + 1));
            frame[6] = UnitId;
            pdu.CopyTo(frame, 7);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeoutMs);
            try
            {
                await s.WriteAsync(frame, cts.Token);
                while (true)
                {
                    var header = new byte[7];
                    await s.ReadExactlyAsync(header, cts.Token);
                    var rid = BinaryPrimitives.ReadUInt16BigEndian(header);
                    var len = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) != 0 || len is < 2 or > 260)
                        throw Malformed("MBAP");
                    var body = new byte[len - 1];
                    await s.ReadExactlyAsync(body, cts.Token);
                    if (rid != id) continue; // คำตอบเก่าที่ค้าง (เคย timeout) — ทิ้ง
                    if ((body[0] & 0x80) != 0)
                    {
                        if (body.Length < 2) throw Malformed("exception");
                        throw new ModbusDeviceException((byte)(body[0] & 0x7F), body[1]);
                    }
                    if (body[0] != pdu[0]) throw Malformed($"FC{pdu[0]:00}");
                    return body;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Close();
                throw new ModbusConnectionException($"PLC ไม่ตอบภายใน {TimeoutMs} ms");
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or EndOfStreamException)
            {
                Close();
                throw new ModbusConnectionException("การเชื่อมต่อ PLC หลุด: " + e.Message);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
