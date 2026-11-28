namespace RetroIde.Adapters.Vice;

internal sealed class ViceMonitorException(byte code) : Exception($"VICE rejected the monitor command (0x{code:x2}).")
{
    internal byte Code { get; } = code;
}
