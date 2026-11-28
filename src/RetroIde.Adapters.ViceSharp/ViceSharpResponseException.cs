using RetroIde.Adapters.ViceSharp.Protocol;

namespace RetroIde.Adapters.ViceSharp;

internal sealed class ViceSharpResponseException(RpcStatusCode code) : Exception($"ViceSharp returned {code}.")
{
    internal RpcStatusCode Code { get; } = code;
}
