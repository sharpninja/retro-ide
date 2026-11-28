using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;

namespace RetroIde.NativeTests;

internal static partial class ProductionAttachmentTests
{
    private const string RecoveryOwner = "native-recovery-fixture";

    private static async Task VerifySafeUaeRetryAsync(McpClient http, McpClient stdio, Guid project, Guid worker, CancellationToken token)
    {
        await VerifyRetryBlockedAsync(http, project, worker, token).ConfigureAwait(false);
        await VerifyRetryBlockedAsync(stdio, project, worker, token).ConfigureAwait(false);
        Console.WriteLine($"HTTP and stdio blocked a second launch while UAE {worker:D} was running.");

        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The native UAE recovery fixture is required.");
        var endpoint = await File.ReadAllTextAsync(Path.Combine(fixture, "recovery-authority.txt"), token).ConfigureAwait(false);
        using var host = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = new Uri(endpoint.TrimEnd('/') + '/', UriKind.Absolute),
        };
        Require(host.BaseAddress.Host == "127.0.0.1" && host.BaseAddress.Scheme == Uri.UriSchemeHttp,
            "The native test authority must be loopback.");
        var credential = await File.ReadAllTextAsync(Path.Combine(fixture, "host-token"), token).ConfigureAwait(false);
        host.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential.Trim());

        var expected = string.Equals(Environment.GetEnvironmentVariable("RETRO_PHASE05_RECOVERY_TERMINAL"), "faulted", StringComparison.Ordinal)
            ? "faulted" : "stopped";
        await EndOriginalWorkerAsync(host, fixture, worker, expected, token).ConfigureAwait(false);
        await VerifyRemappedAuthorityAsync(http, project, worker, endpoint, token).ConfigureAwait(false);

        var retry = await StartForRootAsync(stdio, project, token).ConfigureAwait(false);
        Require(Code(retry) == "ok", $"The original authority could not admit the production retry: {retry.StructuredContent}.");
        var replacement = retry.StructuredContent!.Value.GetProperty("data").GetProperty("session").GetProperty("identity").GetProperty("instanceId").GetGuid();
        Require(replacement != Guid.Empty && replacement != worker, "The production retry did not open a fresh UAE worker.");
        await ReadWorkerStateAsync(host, replacement, "running", token).ConfigureAwait(false);
        await ReadWorkerStateAsync(host, worker, expected, token).ConfigureAwait(false);
        var receipts = await ReadUnconfirmedLaunchesAsync(http, new(StringComparer.Ordinal) { ["rootId"] = project }, token).ConfigureAwait(false);
        Require(receipts.GetArrayLength() == 0, "The IDE retained the confirmed worker's old recovery receipt.");
        Console.WriteLine($"Native UAE authority confirmed {worker:D} {expected}; remapping denied retry; production opened {replacement:D}.");
    }

    private static async Task VerifyRetryBlockedAsync(McpClient transport, Guid project, Guid worker, CancellationToken token)
    {
        var blocked = await StartForRootAsync(transport, project, token).ConfigureAwait(false);
        Require(Code(blocked) == "unknown_outcome" &&
            blocked.StructuredContent!.Value.GetProperty("data").GetProperty("outstandingLaunch").GetProperty("instanceId").GetGuid() == worker,
            $"A retry did not identify the unreconciled UAE worker: {blocked.StructuredContent}.");
    }

    private static async Task VerifyRemappedAuthorityAsync(McpClient transport, Guid project, Guid worker, string remapped, CancellationToken token)
    {
        var path = Environment.GetEnvironmentVariable("UAE_DEVELOPER_CONNECTIONS")
            ?? throw new InvalidOperationException("The UAE fixture connection file is required.");
        var original = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
        var config = JsonNode.Parse(original)!.AsObject();
        config["endpoints"]!["uaeControlHostEndpoint"]!["url"] = remapped;
        try
        {
            await File.WriteAllTextAsync(path, config.ToJsonString(), token).ConfigureAwait(false);
            await VerifyRetryBlockedAsync(transport, project, worker, token).ConfigureAwait(false);
        }
        finally { await File.WriteAllTextAsync(path, original, CancellationToken.None).ConfigureAwait(false); }
    }

    private static async Task EndOriginalWorkerAsync(HttpClient host, string fixture, Guid worker, string expected, CancellationToken token)
    {
        var initial = await ReadWorkerStateAsync(host, worker, "running", token).ConfigureAwait(false);
        var path = $"v1/instances/instance-{worker:N}";
        var before = await host.GetFromJsonAsync<JsonElement>($"{path}/events?after=0", token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(fixture, "Recovery-before-events.json"), before.GetRawText(), token).ConfigureAwait(false);
        if (expected == "faulted")
            await LiveUaeEventRecoveryTests.StopFixtureWorkerAsync(fixture, worker, token).ConfigureAwait(false);
        else
            await RequestWorkerStopAsync(host, path, initial.GetProperty("stateRevision").GetInt64(), token).ConfigureAwait(false);

        JsonElement state;
        while (true)
        {
            state = await host.GetFromJsonAsync<JsonElement>(path, token).ConfigureAwait(false);
            if (string.Equals(state.GetProperty("lifecycleState").GetString(), expected, StringComparison.Ordinal))
                break;
            await Task.Delay(60, token).ConfigureAwait(false);
        }
        if (expected == "faulted")
            await RevokeAfterWorkerExitAsync(host, path, state, token).ConfigureAwait(false);

        var after = await host.GetFromJsonAsync<JsonElement>($"{path}/events?after=0", token).ConfigureAwait(false);
        var final = expected == "faulted" ? "worker_faulted" : "worker_stopped";
        Require(after.EnumerateArray().Any(item => string.Equals(item.GetProperty("eventType").GetString(), final, StringComparison.Ordinal)),
            "The authoritative journal did not record the old worker's termination.");
        await File.WriteAllTextAsync(Path.Combine(fixture, "Recovery-after-events.json"), after.GetRawText(), token).ConfigureAwait(false);
    }

    private static async Task RequestWorkerStopAsync(HttpClient host, string path, long revision, CancellationToken token)
    {
        var leaseId = await AcquireRecoveryLeaseAsync(host, path, token).ConfigureAwait(false);
        var key = new { value = $"recover-{Guid.NewGuid():N}" };
        using var stopResponse = await host.PostAsJsonAsync($"{path}/stop", new
        {
            leaseId, leaseOwner = RecoveryOwner, expectedRevision = revision,
            idempotencyKey = key, correlationId = key,
        }, token).ConfigureAwait(false);
        stopResponse.EnsureSuccessStatusCode();
        var stopped = await stopResponse.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        Require(stopped.GetProperty("accepted").GetBoolean(), "The original UAE worker did not accept its authenticated stop.");
    }

    private static async Task RevokeAfterWorkerExitAsync(HttpClient host, string path, JsonElement exited, CancellationToken token)
    {
        var leaseId = await AcquireRecoveryLeaseAsync(host, path, token).ConfigureAwait(false);
        using var response = await host.PostAsJsonAsync($"{path}/lease/revoke", new { leaseId, owner = RecoveryOwner }, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var revoked = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        Require(revoked.GetProperty("accepted").GetBoolean(), "The host rejected the post-exit fixture lease revocation.");

        var revision = exited.GetProperty("stateRevision").GetInt64();
        var exitCursor = exited.GetProperty("eventCursor").GetProperty("value").GetInt64();
        var events = await host.GetFromJsonAsync<JsonElement>($"{path}/events?after={exitCursor - 1}", token).ConfigureAwait(false);
        Require(events.GetArrayLength() >= 2, "The authoritative ledger did not record both exit and lease revocation.");
        var exit = events[0];
        var latest = events[events.GetArrayLength() - 1];
        Require(string.Equals(exit.GetProperty("eventType").GetString(), "worker_faulted", StringComparison.Ordinal) &&
            string.Equals(latest.GetProperty("eventType").GetString(), "lease_revoked", StringComparison.Ordinal) &&
            latest.GetProperty("cursor").GetProperty("value").GetInt64() > exitCursor &&
            exit.GetProperty("stateRevision").GetInt64() == revision && latest.GetProperty("stateRevision").GetInt64() == revision,
            "The authoritative ledger did not place the lease revocation after the worker exit at the same revision.");
        Console.WriteLine($"Native UAE confirmed worker_faulted before lease_revoked at revision {revision}.");
    }

    private static async Task<JsonElement> AcquireRecoveryLeaseAsync(HttpClient host, string path, CancellationToken token)
    {
        using var response = await host.PostAsJsonAsync($"{path}/lease", new { owner = RecoveryOwner, seconds = 30 }, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        Require(lease.GetProperty("accepted").GetBoolean(), "The host did not release the interrupted launch lease.");
        return lease.GetProperty("lease").GetProperty("id");
    }

    private static async Task<JsonElement> ReadWorkerStateAsync(HttpClient host, Guid worker, string expected, CancellationToken token)
    {
        var instance = $"instance-{worker:N}";
        var state = await host.GetFromJsonAsync<JsonElement>($"v1/instances/{instance}", token).ConfigureAwait(false);
        Require(string.Equals(state.GetProperty("instanceId").GetProperty("value").GetString(), instance, StringComparison.Ordinal) &&
            string.Equals(state.GetProperty("lifecycleState").GetString(), expected, StringComparison.Ordinal),
            "The authenticated UAE authority returned a different worker or execution state.");
        return state;
    }
}
