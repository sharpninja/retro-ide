using System.Text.Json;
using RetroIde.Emulation;

namespace RetroIde.Adapters.ViceSharp;

internal sealed class ViceSharpConnection(Uri endpoint, Guid instance, string? credential)
{
    internal Uri Endpoint { get; } = endpoint;
    internal Guid Instance { get; } = instance;
    internal string? Credential { get; } = credential;
    internal string HostInstance => $"emulator-{Instance:N}";

    internal static async Task<ViceSharpConnection> LoadAsync(SessionTarget.Attach target, JsonElement? project, CancellationToken token)
    {
        var path = Environment.GetEnvironmentVariable("RETROIDE_VICESHARP_CONNECTIONS");
        if (string.IsNullOrWhiteSpace(path))
            throw new FileNotFoundException("The local ViceSharp connection file is not configured.");
        var absolute = Path.GetFullPath(path);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(absolute, token).ConfigureAwait(false));
        var root = document.RootElement;
        var version = Child(root, "version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1)
            throw new InvalidDataException("Use version 1 of the ViceSharp connection settings.");

        var configured = Child(Child(root, "endpoints"), target.EndpointReference);
        if (configured.ValueKind == JsonValueKind.Undefined)
            throw new FileNotFoundException("The ViceSharp endpoint reference is not configured.");
        if (!Uri.TryCreate(Text(configured, "url"), UriKind.Absolute, out var uri) ||
            !(string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) ||
                (uri.IsLoopback && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal))) ||
            !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Use a loopback HTTP or an authenticated HTTPS ViceSharp origin.", nameof(target));

        var instance = target.ExpectedInstance?.InstanceId;
        if (instance is null)
        {
            var settings = Child(project.GetValueOrDefault(), "settings");
            var selected = Text(settings, "instanceId") ?? Text(configured, "instanceId");
            if (selected?.StartsWith("emulator-", StringComparison.Ordinal) == true)
                selected = selected["emulator-".Length..];
            if (!Guid.TryParse(selected, out var id) || id == Guid.Empty)
                throw new ArgumentException("Configure the existing ViceSharp instance ID.", nameof(target));
            instance = id;
        }

        string? credential = null;
        if (Text(configured, "tokenFile") is { } file)
        {
            credential = (await File.ReadAllTextAsync(Path.GetFullPath(file, Path.GetDirectoryName(absolute)!), token).ConfigureAwait(false)).Trim();
            if (credential.Length is < 1 or > 8192 || credential.Any(ch => !char.IsAscii(ch) || char.IsControl(ch) || char.IsWhiteSpace(ch)))
                throw new ArgumentException("The configured ViceSharp credential is invalid.", nameof(target));
        }
        return new(uri, instance.Value, credential);
    }

    private static JsonElement Child(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var child) ? child : default;

    private static string? Text(JsonElement element, string key) =>
        Child(element, key) is { ValueKind: JsonValueKind.String } child ? child.GetString() : null;
}
