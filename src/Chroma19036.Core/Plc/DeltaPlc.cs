using Chroma19036.Core.Modbus;

namespace Chroma19036.Core.Plc;

/// <summary>อ่าน / เขียนสัญญาณ PLC ตาม address ใน config (แยกเป็น interface ให้ทดสอบ handshake ได้โดยไม่มี PLC จริง)</summary>
public interface IPlcIo
{
    Task<bool> ReadBitAsync(PlcAddress a, CancellationToken ct);
    Task WriteBitAsync(PlcAddress a, bool value, CancellationToken ct);
    Task<long> ReadValueAsync(PlcAddress a, CancellationToken ct);
    Task WriteValueAsync(PlcAddress a, long value, CancellationToken ct);
}

/// <summary>
/// PLC Delta ผ่าน Modbus TCP
///  - M = coil (mCoilBase + n) FC01 / FC05 · D = holding register (dRegBase + n) FC03 / FC06
///  - สัญญาณ on/off ชนิด D: ≠ 0 = on (เขียน 1 / 0)
///  - D32 = 2 register low word ก่อน (FC03 2 ตัว / FC16)
/// </summary>
public sealed class DeltaPlc : IPlcIo, IAsyncDisposable
{
    readonly PlcConfig cfg;
    readonly ModbusTcpClient client;

    public DeltaPlc(PlcConfig cfg, int timeoutMs = 1000)
    {
        this.cfg = cfg;
        client = new ModbusTcpClient(cfg.Ip.Trim(), cfg.Port, (byte)cfg.UnitId, timeoutMs);
    }

    public bool Connected => client.Connected;

    public Task ConnectAsync(CancellationToken ct) => client.ConnectAsync(ct);

    public void Close() => client.Close();

    public async Task<bool> ReadBitAsync(PlcAddress a, CancellationToken ct)
    {
        if (a.IsCoil) return (await client.ReadCoilsAsync(cfg.CoilAddress(a), 1, ct))[0];
        return (await client.ReadHoldingRegistersAsync(cfg.RegisterAddress(a), 1, ct))[0] != 0;
    }

    public Task WriteBitAsync(PlcAddress a, bool value, CancellationToken ct) =>
        a.IsCoil
            ? client.WriteSingleCoilAsync(cfg.CoilAddress(a), value, ct)
            : client.WriteSingleRegisterAsync(cfg.RegisterAddress(a), value ? (ushort)1 : (ushort)0, ct);

    public async Task<long> ReadValueAsync(PlcAddress a, CancellationToken ct)
    {
        if (a.IsCoil) return (await client.ReadCoilsAsync(cfg.CoilAddress(a), 1, ct))[0] ? 1 : 0;
        if (a.IsD32)
        {
            var r = await client.ReadHoldingRegistersAsync(cfg.RegisterAddress(a), 2, ct);
            return (long)((uint)r[0] | ((uint)r[1] << 16));
        }
        return (await client.ReadHoldingRegistersAsync(cfg.RegisterAddress(a), 1, ct))[0];
    }

    public Task WriteValueAsync(PlcAddress a, long value, CancellationToken ct)
    {
        if (a.IsCoil) return client.WriteSingleCoilAsync(cfg.CoilAddress(a), value != 0, ct);
        if (a.IsD32)
        {
            var v = (uint)value;
            return client.WriteMultipleRegistersAsync(cfg.RegisterAddress(a), new[] { (ushort)(v & 0xFFFF), (ushort)(v >> 16) }, ct);
        }
        return client.WriteSingleRegisterAsync(cfg.RegisterAddress(a), (ushort)(value & 0xFFFF), ct);
    }

    public ValueTask DisposeAsync() => client.DisposeAsync();
}
