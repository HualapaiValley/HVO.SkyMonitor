using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class IlluminationModeTests
{
    private static readonly Guid ApplicationIdentity = Guid.Parse("65c0dd43-6490-4f10-b972-0f68c79e45a8");

    [TestMethod]
    public void RegisteredStackIsAnExplicitRequestAndLeavesTheRigAndLightingIntact()
    {
        const string preset = CenteredExposureProfile.RegisteredStack;
        var request = CommandLine.Parse([.. Arguments, "--illumination-mode", "ControlledNight", "--stack-preset", preset],
            false, InstallRequest.DefaultProductRoot);
        var answers = JsonNode.Parse(AnswersJson("ControlledNight"))!.AsObject();
        answers["stackPreset"] = preset;
        var saved = InstallAnswers.Parse(System.Text.Encoding.UTF8.GetBytes(answers.ToJsonString()), "camera.answers.json");
        Assert.AreEqual(preset, saved.ToRequest(InstallRequest.DefaultProductRoot).StackPreset);
        var legacy = request with { StackPreset = null };
        Assert.AreNotEqual(CameraAgentInstaller.ComputeRequestSha256(legacy, InstanceId),
            CameraAgentInstaller.ComputeRequestSha256(request, InstanceId));
        var before = JsonNode.Parse(CameraConfiguration.Generate(legacy, ApplicationIdentity).Json)!;
        var after = JsonNode.Parse(CameraConfiguration.Generate(request, ApplicationIdentity).Json)!;
        Assert.IsNull(before["centeredExposure"]);
        Assert.AreEqual(preset, after["centeredExposure"]!["stackPreset"]!.GetValue<string>());
        foreach (var key in new[] { "module", "rig", "schedule" }) Assert.IsTrue(JsonNode.DeepEquals(before[key], after[key]));
        var types = after["pipeline"]!["steps"]!.AsArray().Select(step => step!["type"]!.GetValue<string>()).ToArray();
        CollectionAssert.DoesNotContain(types, "RollingCombination");
        CollectionAssert.Contains(types, "Calibration");
        CollectionAssert.Contains(types, "Storage");
        Assert.ThrowsExactly<InstallUsageException>(() =>
            CommandLine.Parse([.. Arguments, "--stack-preset", "unknown"], false, InstallRequest.DefaultProductRoot));
    }
    private static readonly Guid InstanceId = Guid.Parse("e8260a29-0717-4730-a9ea-7780b3a8d377");
    private static readonly string?[] Modes = [null, "LegacyScalarSolar", "SolarDriven", "ControlledNight"];
    private static readonly string[] Arguments =
    [
        "cameraagent", "install", "--friendly-name", "Camera", "--catalog-bundle", "/srv/catalog.bundle",
        "--image-ref", $"sha256:{new string('a', 64)}"
    ];

    [TestMethod]
    public void OmittedMode_PreservesDefaultIlluminationAndBaselineRequestIdentity()
    {
        var request = Request(null);
        var generated = CameraConfiguration.Generate(request, ApplicationIdentity);
        using var document = JsonDocument.Parse(generated.Json);

        Assert.IsFalse(document.RootElement.GetProperty("module").GetProperty("options").TryGetProperty("illuminationMode", out _));
        // The request identity includes the baseline's default Silo layout.
        Assert.AreEqual(CameraConfigurationDefaults.Current.Generate(request, ApplicationIdentity).Sha256, generated.Sha256);
        Assert.AreEqual(CameraAgentStorageLayout.Silo, request.StorageLayout);
        Assert.AreEqual("8bf1972014afe42e5d514063ca5315711d5080f82aab2cb957c0e14a2051626b",
            CameraAgentInstaller.ComputeRequestSha256(request, InstanceId));
    }

    [TestMethod]
    [DataRow("LegacyScalarSolar")]
    [DataRow("SolarDriven")]
    [DataRow("ControlledNight")]
    public void CommandLine_ExplicitModeIsEmittedAndBoundToCanonicalIdentity(string mode)
    {
        var request = CommandLine.Parse([.. Arguments, "--illumination-mode", mode], false, InstallRequest.DefaultProductRoot);
        AssertConfiguration(request, mode);
    }

    [TestMethod]
    [DataRow("LegacyScalarSolar")]
    [DataRow("SolarDriven")]
    [DataRow("ControlledNight")]
    public void Answers_ExplicitModeRoundTripsIntoTheGeneratedConfiguration(string mode)
    {
        var answers = InstallAnswers.Parse(System.Text.Encoding.UTF8.GetBytes(AnswersJson(mode)), "camera.answers.json");
        var serialized = JsonSerializer.Serialize(answers, InstallAnswersJsonContext.Default.InstallAnswers);
        var restored = InstallAnswers.Parse(System.Text.Encoding.UTF8.GetBytes(serialized), "saved.answers.json");

        AssertConfiguration(restored.ToRequest(InstallRequest.DefaultProductRoot), mode);
    }

    [TestMethod]
    [DataRow("controllednight")]
    [DataRow("ControlledNite")]
    [DataRow("2")]
    [DataRow("")]
    public void InvalidMode_IsAUsageErrorOnTheCommandLineAndInAnswers(string mode)
    {
        var commandError = Assert.ThrowsExactly<InstallUsageException>(() =>
            CommandLine.Parse([.. Arguments, "--illumination-mode", mode], false, InstallRequest.DefaultProductRoot));
        StringAssert.Contains(commandError.Message, "--illumination-mode", StringComparison.Ordinal);
        var answersError = Assert.ThrowsExactly<InstallUsageException>(() =>
        {
            var answers = InstallAnswers.Parse(System.Text.Encoding.UTF8.GetBytes(AnswersJson(mode)), "camera.answers.json");
            answers.ToRequest(InstallRequest.DefaultProductRoot).Validate();
        });
        StringAssert.Contains(answersError.Message, "illumination", StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void ExplicitMode_IsPartOfTheInstallationRequestIdentity()
    {
        var legacy = CameraAgentInstaller.ComputeRequestSha256(Request(null), InstanceId);
        var night = CameraAgentInstaller.ComputeRequestSha256(Request("ControlledNight"), InstanceId);
        var solar = CameraAgentInstaller.ComputeRequestSha256(Request("SolarDriven"), InstanceId);

        Assert.AreNotEqual(legacy, night);
        Assert.AreNotEqual(solar, night);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("LegacyScalarSolar")]
    [DataRow("SolarDriven")]
    [DataRow("ControlledNight")]
    public void CurrentResumeIdentity_MatchesOnlyTheRecordedIllumination(string? mode)
    {
        var request = Request(mode);
        var retained = CameraAgentInstaller.ComputeRequestSha256(request, InstanceId);

        Assert.IsTrue(CameraAgentInstaller.RequestIdentityMatches(retained, request with { Resume = true }, InstanceId));
        foreach (var differentMode in Modes.Where(candidate => candidate != mode))
        {
            Assert.IsFalse(CameraAgentInstaller.RequestIdentityMatches(retained, Request(differentMode), InstanceId),
                $"A request recorded with {mode ?? "omitted"} lighting must refuse {differentMode ?? "omitted"} lighting.");
        }
    }

    [TestMethod]
    public void ControlledNight_MatchesTheRetainedGenerationFourRuntimeAcceptanceFixture()
    {
        var generation = CameraConfigurationDefaults.Shipped.Single(static defaults => defaults.Id == "installer-defaults-4");
        var generated = generation.Generate(Request("ControlledNight"), ApplicationIdentity);
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "installer-controlled-night.json")));

        Assert.AreEqual(generated.Sha256, CanonicalSha256(fixture.RootElement));
    }

    [TestMethod]
    [DataRow("2")]
    [DataRow("true")]
    public void Answers_NonStringIlluminationIsRejected(string value)
    {
        var json = JsonNode.Parse(AnswersJson("ControlledNight"))!.AsObject();
        json["illuminationMode"] = JsonNode.Parse(value);
        Assert.ThrowsExactly<InstallUsageException>(() =>
            InstallAnswers.Parse(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()), "camera.answers.json"));
    }

    internal static string CanonicalSha256(JsonElement element)
        => Convert.ToHexStringLower(Convert.FromHexString(CaptureContractJson.ComputeCanonicalJsonSha256(element)));

    internal static InstallRequest Request(string? mode)
    {
        var json = JsonSerializer.SerializeToNode(new InstallRequest
        {
            FriendlyName = "Camera",
            CatalogBundle = "/srv/catalog.bundle",
            ImageReference = $"sha256:{new string('a', 64)}"
        }, InstallRequestJsonContext.Default.InstallRequest)!.AsObject();
        if (mode is not null) json["illuminationMode"] = mode;
        return JsonSerializer.Deserialize(json, InstallRequestJsonContext.Default.InstallRequest)!;
    }

    private static string AnswersJson(string mode) => $$"""
        {"schemaVersion":1,"instanceId":"{{InstanceId:D}}","friendlyName":"Camera",
         "catalogBundle":"/srv/catalog.bundle","imageReference":"sha256:{{new string('a', 64)}}",
         "illuminationMode":{{JsonSerializer.Serialize(mode)}}}
        """;

    private static void AssertConfiguration(InstallRequest request, string mode)
    {
        request.Validate();
        var generated = CameraConfiguration.Generate(request, ApplicationIdentity);
        using var document = JsonDocument.Parse(generated.Json);
        Assert.AreEqual(mode, document.RootElement.GetProperty("module").GetProperty("options").GetProperty("illuminationMode").GetString());
        Assert.AreEqual(generated.Sha256, CanonicalSha256(document.RootElement));
        var legacy = CameraConfiguration.Generate(Request(null), ApplicationIdentity);
        Assert.AreNotEqual(legacy.Sha256, generated.Sha256);
        Assert.AreEqual(legacy.RigProfileSha256, generated.RigProfileSha256);
        Assert.AreEqual(legacy.ScheduleSha256, generated.ScheduleSha256);
        var legacyJson = JsonNode.Parse(legacy.Json)!.AsObject();
        var changedJson = JsonNode.Parse(generated.Json)!.AsObject();
        changedJson["module"]!["options"]!.AsObject().Remove("illuminationMode");
        Assert.IsTrue(JsonNode.DeepEquals(legacyJson, changedJson), "Only the requested module option may change.");
    }
}
