using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using RetroIde.Emulation;

namespace RetroIde.Adapters.Vice;

internal sealed record ViceInspection(ushort? CpuBank, IReadOnlyDictionary<byte, ViceInspection.Register> Registers)
{
    internal static async Task<ViceInspection> NegotiateAsync(ViceMonitor monitor, CancellationToken token)
    {
        var version = await monitor.ExchangeAsync(0x85, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
        if (version.Length < 5 || version[0] != 4 || version[1] != 3 || version[2] < 10)
            throw new InvalidDataException("VICE 3.10 or a later 3.x release is required.");

        var banks = await monitor.ExchangeAsync(0x82, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
        ushort? cpuBank = null;
        foreach (var item in Items(banks))
        {
            if (item.Length < 3)
                throw new InvalidDataException("VICE returned an incomplete memory bank.");
            if (string.Equals(ReadName(item.Span[2..]), "cpu", StringComparison.OrdinalIgnoreCase))
                cpuBank = BinaryPrimitives.ReadUInt16LittleEndian(item.Span);
        }

        var registers = await monitor.ExchangeAsync(0x83, new byte[] { 0 }, token).ConfigureAwait(false);
        var descriptions = new Dictionary<byte, Register>();
        foreach (var item in Items(registers))
        {
            if (item.Length < 3)
                throw new InvalidDataException("VICE returned an incomplete register description.");
            var width = item.Span[1];
            if (width is > 0 and <= 16)
                descriptions.Add(item.Span[0], new(ReadName(item.Span[2..]).ToLowerInvariant(), width));
        }

        var inspection = new ViceInspection(cpuBank, descriptions);
        if (cpuBank is not null)
            _ = await inspection.ReadMemoryAsync(monitor, 0, 1, token).ConfigureAwait(false);
        if (descriptions.Count > 0 && (await inspection.ReadRegistersAsync(monitor, token).ConfigureAwait(false)).IsEmpty)
            throw new InvalidDataException("VICE advertised registers and produced no values.");

        return inspection;
    }

    internal async Task<ImmutableArray<byte>> ReadMemoryAsync(ViceMonitor monitor, ushort start, int count, CancellationToken token)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), start);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(3), checked((ushort)(start + count - 1)));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), CpuBank!.Value);
        var response = await monitor.ExchangeAsync(0x01, body, token).ConfigureAwait(false);
        if (response.Length != count + 2 || BinaryPrimitives.ReadUInt16LittleEndian(response) != count)
            throw new InvalidDataException("The VICE memory response did not match the requested byte count.");
        return ImmutableArray.Create(response, 2, count);
    }

    internal async Task<ImmutableArray<IRegisterPort.RegisterValue>> ReadRegistersAsync(ViceMonitor monitor, CancellationToken token)
    {
        var response = await monitor.ExchangeAsync(0x31, new byte[] { 0 }, token).ConfigureAwait(false);
        var values = ImmutableArray.CreateBuilder<IRegisterPort.RegisterValue>();
        foreach (var item in Items(response))
        {
            if (item.Length < 3)
                throw new InvalidDataException("VICE returned an incomplete register value.");
            if (!Registers.TryGetValue(item.Span[0], out var register))
                continue;

            var value = BinaryPrimitives.ReadUInt16LittleEndian(item.Span[1..]);
            ImmutableArray<byte> bytes = register.Width <= 8 ? [(byte)value] : [(byte)(value >> 8), (byte)value];
            values.Add(new(register.Name, register.Width, bytes, Writable: false));
        }
        return values.ToImmutable();
    }

    private static IEnumerable<ReadOnlyMemory<byte>> Items(byte[] data)
    {
        if (data.Length < 2)
            throw new InvalidDataException("VICE returned an incomplete item list.");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data);
        var offset = 2;
        for (var index = 0; index < count; index++)
        {
            if (offset == data.Length)
                throw new InvalidDataException("VICE ended an item list early.");
            var size = data[offset++];
            if (size > data.Length - offset)
                throw new InvalidDataException("A VICE item exceeds its frame.");
            yield return data.AsMemory(offset, size);
            offset += size;
        }
    }

    private static string ReadName(ReadOnlySpan<byte> item)
    {
        var size = item[0];
        if (size == 0 || size > item.Length - 1)
            throw new InvalidDataException("VICE returned an invalid item name.");
        return Encoding.ASCII.GetString(item.Slice(1, size));
    }

    internal sealed record Register(string Name, int Width);
}
