using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Testing;
using Xunit;

namespace RetroIde.IntegrationTests;

public sealed class ProjectLaunchPresetSchemaTests
{
    private const string Fourth = """
        {
          "version": 1,
          "id": "fourth",
          "label": "Fourth",
          "machine": { "id": "Custom" },
          "connection": {
            "adapter": "retro-launch-fixture",
            "bundle": { "bucket": "custom", "id": "fourth" },
            "mode": "launch",
            "settings": { "providedByAdapter": [1, true, {"extra": 2}] }
          }
        }
        """;

    [Theory]
    [InlineData("uae.json")]
    [InlineData("vice.json")]
    [InlineData("vice-sharp.json")]
    public void Shipped_presets_pass_both_shared_validators(string file) =>
        AssertValidation(ReadProfile(file), expected: true);

    /// <summary>TEST-RETRO-002#verify-ac-profile-contract. Both validators apply the same shared contract to external presets.</summary>
    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("version", true)]
    [InlineData("missing-bundle", false)]
    [InlineData("blank-label", false)]
    [InlineData("invalid-id", false)]
    [InlineData("invalid-optional-machine-field", false)]
    [InlineData("invalid-optional-entry-point", false)]
    [InlineData("invalid-argument", false)]
    [InlineData("attach-without-endpoint", false)]
    [InlineData("attach-with-endpoint", true)]
    public void External_and_malformed_presets_have_the_same_schema_and_runtime_verdict(string scenario, bool expected)
    {
        var value = JsonNode.Parse(Fourth)!.AsObject();
        var target = value["connection"]!.AsObject();
        switch (scenario)
        {
            case "version": value["version"] = JsonNode.Parse("1.0"); break;
            case "missing-bundle": target.Remove("bundle"); break;
            case "blank-label": value["label"] = " \t"; break;
            case "invalid-id": value["id"] = "A B"; break;
            case "invalid-optional-machine-field": value["machine"]!["video"] = 17; break;
            case "invalid-optional-entry-point": target["entryPoint"] = null; break;
            case "invalid-argument": target["arguments"] = new JsonArray("ok", "bad\0"); break;
            case "attach-without-endpoint": target["mode"] = "attach"; break;
            case "attach-with-endpoint":
                target["mode"] = "attach";
                target["endpointSetting"] = "customHost";
                break;
        }
        AssertValidation(value.ToJsonString(), expected);
    }

    [Fact]
    public async Task The_shared_contract_passes_an_opaque_payload_for_provider_validation()
    {
        var preset = AssertValidation(Fourth, expected: true)!;
        Assert.Equal(2, preset.Plan.ProviderSettings!.Value.GetProperty("settings")
            .GetProperty("providedByAdapter")[2].GetProperty("extra").GetInt32());
        var executable = Path.GetTempFileName();
        try
        {
            var request = new SessionRequest(AdapterContract.CurrentVersion, preset.Id, preset.BundleId, "1.0.0",
                new SessionTarget.Launch(executable, SessionClosePolicy.StopOwnedHost))
            {
                ProviderSettings = preset.Plan.ProviderSettings,
            };
            var reply = await new LaunchAdapterFixture().OpenAsync(request, TestContext.Current.CancellationToken).ConfigureAwait(false);
            Assert.False(reply.Succeeded);
            Assert.Equal(AdapterErrorCodes.InvalidArgument, reply.Error.Code, StringComparer.Ordinal);
        }
        finally { File.Delete(executable); }
    }

    private static ProjectLaunchPreset? AssertValidation(string json, bool expected)
    {
        var schema = JsonSchema.FromText(ReadProfile("profile.schema.json"));
        using var doc = JsonDocument.Parse(json);
        var runtime = ProjectLaunchPreset.Parse(doc.RootElement);
        var published = schema.Evaluate(JsonNode.Parse(json)).IsValid;
        Assert.Equal(expected, runtime is not null);
        Assert.Equal(expected, published);
        return runtime;
    }

    private static string ReadProfile(string file)
    {
        using var source = typeof(ProjectLaunchPresetSchemaTests).Assembly.GetManifestResourceStream($"RetroIde.TestProfiles.{file}");
        using var reader = new StreamReader(source ?? throw new InvalidOperationException($"Test resource {file} is missing."));
        return reader.ReadToEnd();
    }
}
