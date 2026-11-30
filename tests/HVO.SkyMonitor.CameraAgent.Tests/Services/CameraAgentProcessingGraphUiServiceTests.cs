using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Tests.Components;
using HVO.SkyMonitor.CameraAgent.Tests.Endpoints;
using HVO.SkyMonitor.Common.Security;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Services;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Services")]
public sealed class CameraAgentProcessingGraphUiServiceTests
{
    [TestMethod]
    [DataRow("MeasuredAstrometry", "\"captureStride\":\"120\"", "Use a JSON number without quotes")]
    [DataRow("Storage", "\"publishArchive\":\"true\"", "must be true or false")]
    [DataRow("RollingCombination", "\"recipe\":\"mixed-gain-normalized-mean\",\"windowSize\":\"7\"", "Use a JSON number without quotes")]
    [DataRow("RollingCombination", "\"recipe\":\"mixed-gain-normalized-mean\",\"windowSize\":5,\"WINDOWSIZE\":7", "Remove duplicate members")]
    [DataRow("Calibration", "\"strategy\":\"None\",\"STRATEGY\":\"SyntheticReferences\"",
        "processing.options.duplicate-member steps[0].options.STRATEGY: Member 'STRATEGY' appears more than once, ignoring case. Remove duplicate members",
        true)]
    public async Task RawNodeOptionsPreflightRejectsAmbiguousTokensBeforeCompileOrSave(string alias, string members, string guidance,
        bool centered = false)
    {
        var raw = JsonSerializer.Deserialize<JsonElement>("{" + members + ",\"future\":{\"keep\":1e+02}}");
        var before = raw.GetRawText();
        var pipeline = new CapturePipelineConfig([new(alias, "preflight", Options: raw)]);
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        var service = CreateService(operations.Object, authorized: true, factory.Object, centered);
        var preview = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);
        var create = await service.CreateRevisionAsync("preflight", "1", pipeline, "create", null, CancellationToken.None).ConfigureAwait(false);
        foreach (var (kind, message) in new[] { (preview.Kind, preview.Message), (create.Kind, create.Message) })
        {
            Assert.AreEqual(OperatorUiResultKind.Invalid, kind);
            StringAssert.Contains(message!, guidance, StringComparison.Ordinal);
            StringAssert.Contains(message!, "steps[0].options.", StringComparison.Ordinal);
        }
        Assert.AreEqual(before, pipeline.Steps[0].Options!.Value.GetRawText());
        operations.VerifyNoOtherCalls();
        factory.VerifyNoOtherCalls();
    }

    private static readonly DateTimeOffset Now = ProcessingExecutionPagesTests.Now;

    [TestMethod]
    public async Task MissingSourceCannotBePreviewedOrSavedAsANewGraph()
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadRevisionSourceAsync("missing", It.IsAny<CancellationToken>())).ReturnsAsync((ProcessingGraphRevisionSource?)null);
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        var service = CreateService(operations.Object, true, factory.Object);
        var pipeline = new CapturePipelineConfig([new("Preview", DependsOn: ["$raw"])]);
        var preview = await service.PreviewAsync(pipeline, "missing", CancellationToken.None).ConfigureAwait(false);
        var save = await service.CreateRevisionAsync("copy", "1", pipeline, "save", null, "missing", CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Invalid, preview.Kind);
        Assert.AreEqual(OperatorUiResultKind.NotFound, save.Kind);
        operations.Verify(value => value.ReadRevisionSourceAsync("missing", It.IsAny<CancellationToken>()), Times.Exactly(2));
        operations.VerifyNoOtherCalls();
        factory.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("retained")]
    [DataRow("expired")]
    [DataRow("missing")]
    [DataRow("temporary")]
    [DataRow("bounded")]
    [DataRow("corrupt")]
    [DataRow("absent")]
    public async Task ManifestStateKeepsReadableJournalAndShowsSpecificSafeReasonFromOneRead(string state)
    {
        var execution = ProcessingExecutionPagesTests.Execution(Guid.NewGuid(), ProcessingGraphExecutionClass.Live, ProcessingGraphExecutionStatus.Completed);
        var journal = new ProcessingGraphExecutionDetail(execution, []);
        // The manifest evidence carries private text the page must never show, whatever its state.
        var evidence = CameraAgentProcessingGraphOperationsEndpointsTests.ManifestDetail();
        var read = state switch
        {
            "retained" => new ProcessingGraphExecutionDetailWithRunManifest(journal, evidence),
            "expired" => new(journal, evidence with { Nodes = [evidence.Nodes[0] with { ArtifactBindingsRetained = false }] }),
            "missing" => new(journal, evidence with { Nodes = [], FrozenNodeCount = 1 }),
            "temporary" => new(journal, null, ProcessingRunManifestEvidenceFailure.Unavailable),
            "bounded" => new(journal, null, ProcessingRunManifestEvidenceFailure.ExceedsBounds),
            "corrupt" => new(journal, null, ProcessingRunManifestEvidenceFailure.Corrupt),
            _ => new(journal, null)
        };
        // Strict: the page may make this one read. The manifest read it used to make is not set up and would throw.
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadExecutionDetailWithRunManifestAsync(execution.ExecutionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(read);
        var result = await CreateService(operations.Object, authorized: true)
            .GetExecutionDetailAsync(execution.ExecutionId, CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(execution.ExecutionId, result.Value!.Execution.ExecutionId);
        Assert.AreEqual(state switch
        {
            "retained" => null,
            "expired" => CameraAgentRunManifest.ArtifactEvidenceUnavailableReason,
            "temporary" => "The run manifest is temporarily unavailable. Refresh the run to try again.",
            "bounded" => ProcessingRunManifestBounds.UnavailableReason,
            "corrupt" => CameraAgentRunManifest.CorruptReason,
            _ => CameraAgentRunManifest.MissingReason
        }, result.Value.ManifestUnavailableReason);
        Assert.IsFalse(JsonSerializer.Serialize(result.Value).Contains("sentinel", StringComparison.Ordinal));
        operations.Verify(value => value.ReadExecutionDetailWithRunManifestAsync(execution.ExecutionId, It.IsAny<CancellationToken>()), Times.Once);
        operations.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task EnvironmentPolicyFailureIsInvalidAndExplainedWithoutExposingInternalDetails()
    {
        var pipeline = new CapturePipelineConfig([new("EnvironmentPresentationLayer", "environment",
            Options: JsonSerializer.Deserialize<JsonElement>("""{"widthPixels":1936,"heightPixels":1216,"environmentalKinds":["SkyQuality"]}"""))]);
        var failure = new ValidationException("Environmental observations SkyQuality are outside the configured association policy. /private/configuration.json");
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.CreateRevisionAsync("environment", "2", pipeline, "create", "owner-id", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        factory.Setup(value => value.PreviewPlan(It.IsAny<CameraModuleConfig>())).Throws(failure);
        var service = CreateService(operations.Object, authorized: true, factory.Object);
        var preview = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);
        var saved = await service.CreateRevisionAsync("environment", "2", pipeline, "create", null, CancellationToken.None).ConfigureAwait(false);
        foreach (var result in new[] { (preview.Kind, preview.Message), (saved.Kind, saved.Message) })
        {
            Assert.AreEqual(OperatorUiResultKind.Invalid, result.Kind);
            Assert.AreEqual("Selected environmental observations are outside the configured association policy. Choose configured kinds or an empty selection; selecting a kind does not enable a sensor or provider.", result.Message);
        }
    }

    [TestMethod]
    [DataRow("Preview", "\"AsinhStrength\":\"4\"")]
    [DataRow("CalibratedPreview", "\"AsinhStrength\":\"4\"")]
    [DataRow("CombinedPreview", "\"AsinhStrength\":\"4\"")]
    [DataRow("Preview", "\"BlackPercentile\":0.25,\"blackPercentile\":0.5")]
    [DataRow("CalibratedPreview", "\"BlackPercentile\":0.25,\"blackPercentile\":0.5")]
    [DataRow("CombinedPreview", "\"BlackPercentile\":0.25,\"blackPercentile\":0.5")]
    public async Task FixedPreviewScalarEditsPreserveInactiveMembersThroughPreviewAndCreate(string alias, string inactive)
    {
        var sourceText = "{ \"FixedTransfer\":{\"BlackLevel\":0,\"WhiteLevel\":65535,\"Gamma\":1}, " + inactive + ", \"future\":[1e+02] }";
        var source = JsonDocument.Parse(sourceText).RootElement.Clone();
        var descriptor = ProcessingNodeOptionsForm.DescriptorFor(alias, source)!;
        Assert.AreEqual("fixed-preview-v1", descriptor.StepVersion);
        var form = new ProcessingNodeOptionsForm(descriptor, source);
        form.Set("outputVariant", "fixed-custom");
        Assert.IsTrue(form.TryBuild(out var edited, out var errors), string.Join(' ', errors));
        var expected = sourceText[..^2] + ",\"outputVariant\":\"fixed-custom\" }";
        Assert.AreEqual(expected, edited!.Value.GetRawText());
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        PreviewProcessingStepOptions runtime = alias switch
        {
            "CalibratedPreview" => edited.Value.Deserialize<CalibratedPreviewProcessingStepOptions>(jsonOptions)!,
            "CombinedPreview" => edited.Value.Deserialize<CombinedPreviewProcessingStepOptions>(jsonOptions)!,
            _ => edited.Value.Deserialize<PreviewProcessingStepOptions>(jsonOptions)!
        };
        var validation = new List<ValidationResult>();
        Assert.IsTrue(Validator.TryValidateObject(runtime, new ValidationContext(runtime), validation, true));

        var pipeline = new CapturePipelineConfig([new(alias, "fixed", Options: edited, DependsOn: ["$raw"])]);
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.CreateRevisionAsync("fixed", "2", pipeline, "create", "owner-id", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessingGraphRevisionState("rev-new", "fixed", "2", ProcessingGraphRevisionLifecycle.Draft,
                new string('A', 64), new string('B', 64), new string('C', 64), Now, null, null, null));
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        factory.Setup(value => value.PreviewPlan(It.Is<CameraModuleConfig>(config => config.Pipeline == pipeline)))
            .Returns(new CaptureProcessingPlanPreview(pipeline.SchemaVersion, pipeline.DependencyPolicy, new string('D', 64), new string('E', 64), [], []));
        var service = CreateService(operations.Object, authorized: true, factory.Object);

        var preview = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);
        var created = await service.CreateRevisionAsync("fixed", "2", pipeline, "create", null, CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(preview.IsSuccess, preview.Message);
        Assert.IsTrue(created.IsSuccess, created.Message);
        Assert.AreEqual(ProcessingGraphRevisionLifecycle.Draft, created.Value!.Lifecycle);
        Assert.AreEqual(expected, pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.AreEqual(sourceText, source.GetRawText());
        factory.Verify(value => value.PreviewPlan(It.IsAny<CameraModuleConfig>()), Times.Once);
        operations.Verify(value => value.CreateRevisionAsync("fixed", "2", pipeline, "create", "owner-id", null, It.IsAny<CancellationToken>()), Times.Once);
        operations.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("ImageQuality")]
    [DataRow("WeatherCloudOverlay")]
    public async Task ScalarDraftAuthorizationAndIdentifierValidationPrecedePersistence(string alias)
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var pipeline = new CapturePipelineConfig([
            new(alias, "quality", 17, JsonSerializer.SerializeToElement(new { outputVariant = " " }), ["$raw"])
        ]);
        var denied = await CreateService(operations.Object, authorized: false)
            .CreateRevisionAsync("quality", "2", pipeline, "key", null, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, denied.Kind);
        var invalid = await CreateService(operations.Object, authorized: true)
            .CreateRevisionAsync("quality", "2", pipeline, "key", null, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Invalid, invalid.Kind);
        StringAssert.Contains(invalid.Message!, "processing.options.not-allowed", StringComparison.Ordinal);
        operations.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task FrameFactsDraftAuthorizationAndSemanticValidationStayAtTheServiceBoundary()
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var pipeline = new CapturePipelineConfig([new CaptureProcessingStepConfig(
            HVO.SkyMonitor.Processing.FrameFactsPresentation.StepAlias, "facts", 70,
            JsonSerializer.SerializeToElement(new { topLeftTemplate = "{{unknown.token}}" }), ["$raw"])]);
        var denied = CreateService(operations.Object, authorized: false);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, (await denied.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false)).Kind);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, (await denied.CreateRevisionAsync("facts", "2", pipeline, "key", null, CancellationToken.None).ConfigureAwait(false)).Kind);
        var allowed = CreateService(operations.Object, authorized: true);
        var invalid = await allowed.CreateRevisionAsync("facts", "2", pipeline, "key", null, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Invalid, invalid.Kind);
        StringAssert.Contains(invalid.Message!, "frame-facts.unknown-token", StringComparison.Ordinal);
        operations.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task GetExecutions_ReadsBothClassesWithinTheBoundAndSummarizesAsync()
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadExecutionsAsync(ProcessingGraphExecutionClass.Live, 50, It.IsAny<CancellationToken>()))
            .ReturnsAsync([ProcessingExecutionPagesTests.Execution(Guid.NewGuid(), ProcessingGraphExecutionClass.Live, ProcessingGraphExecutionStatus.Running)]);
        operations.Setup(value => value.ReadExecutionsAsync(ProcessingGraphExecutionClass.Replay, 50, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var service = CreateService(operations.Object, authorized: true);

        var result = await service.GetExecutionsAsync(5000, CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(50, result.Value!.MaximumPerClass);
        Assert.HasCount(1, result.Value.Live);
        Assert.IsEmpty(result.Value.Replay);
        Assert.IsTrue(result.Value.HasActiveWork);
        Assert.AreEqual(1, result.Value.Running(ProcessingGraphExecutionClass.Live));
        Assert.AreEqual(Now, result.Value.ReadUtc);
    }

    [TestMethod]
    public async Task GetExecutionDetail_DropsLeaseOwnersAndMapsNotFoundAsync()
    {
        var executionId = Guid.NewGuid();
        var execution = ProcessingExecutionPagesTests.Execution(executionId, ProcessingGraphExecutionClass.Replay, ProcessingGraphExecutionStatus.Completed);
        var detail = new ProcessingGraphExecutionDetail(execution,
        [
            new ProcessingGraphExecutionNodeState("preview", true, new string('P', 64), "Completed", "/var/lib/secret failed", 1, Now, Now,
                [], [new ProcessingGraphNodeAttemptState(1, "runner-host-secret-7", Now, Now, "Completed", HVO.SkyMonitor.Processing.ProcessingOutcomeStatus.Produced, null, TimeSpan.FromSeconds(1),
                    HVO.SkyMonitor.CameraAgent.Common.Capture.Processing.ProcessingNodeExecutionRoute.InProcess)],
                 [new ProcessingGraphExecutionOutputState(0, new string('O', 64), Guid.NewGuid(), FrameArtifactRole.Preview, "display", "Missing", "/var/lib/secret failed", false)])
              {
                  NormalizationPlanIdentitySha256 = new string('A', 64),
                  NormalizationInputs = [new(0, Guid.NewGuid(), Guid.NewGuid(), 0, "excluded", "/var/lib/secret failed")],
                  Dependencies = [new HVO.SkyMonitor.Processing.ProcessingGraphDependencyDefinition("$raw")],
                  OutputContracts = [new HVO.SkyMonitor.Processing.ProcessingGraphProductContract(
                      FrameArtifactRole.Metadata, "custom-assessment", HVO.SkyMonitor.Processing.ProcessingProductKind.Metadata,
                      new HVO.SkyMonitor.Processing.ProcessingRecipeDefinition(
                          HVO.SkyMonitor.Processing.BuiltInProcessingRecipes.CloudAssessment, "1.0.0", "test", HVO.SkyMonitor.Processing.ProcessingOperationKind.Analyzer))]
              }
        ]);
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadExecutionDetailWithRunManifestAsync(executionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessingGraphExecutionDetailWithRunManifest(detail, detail));
        operations.Setup(value => value.ReadExecutionDetailWithRunManifestAsync(It.Is<Guid>(id => id != executionId), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessingGraphExecutionDetailWithRunManifest?)null);
        var service = CreateService(operations.Object, authorized: true);

        var found = await service.GetExecutionDetailAsync(executionId, CancellationToken.None).ConfigureAwait(false);
        var missing = await service.GetExecutionDetailAsync(Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(found.IsSuccess);
        var serialized = JsonSerializer.Serialize(found.Value);
        Assert.IsFalse(serialized.Contains("runner-host-secret-7", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("/var/lib/", StringComparison.Ordinal), "path-like reasons are withheld on the graph path too");
        Assert.AreEqual(CameraAgentReplayUiService.Sanitize("/var/lib/secret failed"), found.Value!.Nodes[0].Reason);
        Assert.AreEqual(CameraAgentReplayUiService.Sanitize("/var/lib/secret failed"), found.Value.Nodes[0].Outputs[0].AvailabilityReason);
        Assert.IsFalse(serialized.Contains("LeaseOwner", StringComparison.Ordinal));
        Assert.AreEqual(CameraAgentReplayUiService.Sanitize("/var/lib/secret failed"), found.Value.Nodes[0].NormalizationInputs.Single().ExclusionReason);
        Assert.AreEqual("Produced", found.Value!.Nodes[0].Attempts[0].Outcome);
        Assert.AreEqual("$raw", found.Value.Nodes[0].Dependencies.Single().ProducerId);
        Assert.AreEqual("custom-assessment", found.Value.Nodes[0].OutputContracts.Single().Variant);
        Assert.AreEqual(OperatorUiResultKind.NotFound, missing.Kind);
        Assert.AreEqual("The execution was not found.", missing.Message);
    }

    [TestMethod]
    [DataRow("Cannot read /private/sentinel-capture.json", false)]
    [DataRow("Cannot read abcdefghijklmnopqrstuvwxyz012345", true)]
    public async Task GetExecutionDetailSanitizesUnavailableRegionalVisibility(string privateReason, bool executionFailure)
    {
        var execution = ProcessingExecutionPagesTests.Execution(
            Guid.NewGuid(), ProcessingGraphExecutionClass.Live, ProcessingGraphExecutionStatus.Failed) with
        {
            FailureReason = executionFailure ? privateReason : null
        };
        var node = new ProcessingGraphExecutionNodeState("regional-visibility", false, new string('A', 64),
            "TerminalFailure", executionFailure ? null : privateReason, 1, Now, Now, [], [], [])
        {
            OutputContracts = [new(FrameArtifactRole.Metadata, RegionalStellarVisibilityProducts.Variant,
                ProcessingProductKind.Metadata, RegionalStellarVisibilityProducts.Definition,
                SchemaVersion: RegionalStellarVisibilityProducts.SchemaVersion)]
        };
        var detail = new ProcessingGraphExecutionDetail(execution, [node]);
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadExecutionDetailWithRunManifestAsync(execution.ExecutionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessingGraphExecutionDetailWithRunManifest(detail, null));
        var service = CreateService(operations.Object, authorized: true, regionalReader: new CaptureRegionalStellarVisibilityReader(null!));

        var result = await service.GetExecutionDetailAsync(execution.ExecutionId, CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(result.IsSuccess, result.Message);
        var regional = result.Value?.RegionalStellarVisibility;
        Assert.IsNotNull(regional);
        Assert.IsNull(regional.Assessment);
        Assert.AreEqual(CameraAgentReplayUiService.Sanitize(privateReason), regional.UnavailableReason);
        Assert.IsFalse(JsonSerializer.Serialize(result.Value).Contains(privateReason, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetLiveExecutionId_UsesExactCaptureIdentityAndReportsMissingAsync()
    {
        var captureId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadLiveExecutionIdAsync(captureId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(executionId);
        operations.Setup(value => value.ReadLiveExecutionIdAsync(It.Is<Guid>(id => id != captureId), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)null);
        var service = CreateService(operations.Object, authorized: true);

        var found = await service.GetLiveExecutionIdAsync(captureId, CancellationToken.None).ConfigureAwait(false);
        var missing = await service.GetLiveExecutionIdAsync(Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(found.IsSuccess);
        Assert.AreEqual(executionId, found.Value!.ExecutionId);
        Assert.AreEqual(OperatorUiResultKind.NotFound, missing.Kind);
        operations.Verify(value => value.ReadExecutionsAsync(It.IsAny<ProcessingGraphExecutionClass?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task Reads_WhenDeniedOrFailing_ReturnFixedStatesAsync()
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.GetRegistryAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("/var/lib/secret"));
        var denied = CreateService(operations.Object, authorized: false);
        var failing = CreateService(operations.Object, authorized: true);

        var deniedResult = await denied.GetExecutionsAsync(10, CancellationToken.None).ConfigureAwait(false);
        var failingResult = await failing.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Unauthorized, deniedResult.Kind);
        Assert.AreEqual(OperatorUiResultKind.Unavailable, failingResult.Kind);
        Assert.AreEqual("Current graph registry data is unavailable.", failingResult.Message);
        operations.Verify(value => value.ReadExecutionsAsync(It.IsAny<ProcessingGraphExecutionClass?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SelectionOfSupersededRevisionReturnsSafeRemedyAsync(bool rollback)
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ActivateRevisionAsync("rev-old", 6, "key", "owner-id", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProcessingGraphRevisionSupersededException("private-plan-sentinel"));
        operations.Setup(value => value.RollbackRevisionAsync("rev-old", 6, "key", "owner-id", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProcessingGraphRevisionSupersededException("private-plan-sentinel"));
        var service = CreateService(operations.Object, authorized: true);

        var result = rollback
            ? await service.RollbackAsync("rev-old", 6, "key", null, CancellationToken.None).ConfigureAwait(false)
            : await service.ActivateAsync("rev-old", 6, "key", null, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Conflict, result.Kind);
        Assert.AreEqual(ProcessingGraphRevisionSupersededException.SafeMessage, result.Message);
        Assert.IsFalse(result.Message!.Contains("private-plan-sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Mutations_CarryTheOwnerActorAndMapConflictsAsync()
    {
        var registry = new ProcessingGraphRegistryState(ProcessingGraphRegistryMode.Named, "rev-2", "rev-1", 7, []);
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ActivateRevisionAsync("rev-2", 6, "key-1", "owner-id", "go", It.IsAny<CancellationToken>())).ReturnsAsync(registry);
        operations.Setup(value => value.RetireRevisionAsync("rev-1", 6, "key-2", "owner-id", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProcessingGraphStoreConflictException("stale"));
        operations.Setup(value => value.ValidateRevisionAsync("rev-9", "key-3", "owner-id", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("rev-9"));
        operations.Setup(value => value.RollbackRevisionAsync("rev-1", 6, "key-4", "owner-id", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cannot roll back to the active revision"));
        var service = CreateService(operations.Object, authorized: true);

        var activated = await service.ActivateAsync("rev-2", 6, "key-1", "go", CancellationToken.None).ConfigureAwait(false);
        var conflict = await service.RetireAsync("rev-1", 6, "key-2", null, CancellationToken.None).ConfigureAwait(false);
        var missing = await service.ValidateAsync("rev-9", "key-3", null, CancellationToken.None).ConfigureAwait(false);
        var invalid = await service.RollbackAsync("rev-1", 6, "key-4", null, CancellationToken.None).ConfigureAwait(false);
        var denied = await CreateService(operations.Object, authorized: false).ActivateAsync("rev-2", 6, "key-1", "go", CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(activated.IsSuccess, $"{activated.Kind}: {activated.Message}");
        Assert.AreEqual(7, activated.Value!.StateVersion);
        Assert.AreEqual(OperatorUiResultKind.Conflict, conflict.Kind);
        Assert.AreEqual(OperatorUiResultKind.NotFound, missing.Kind);
        Assert.AreEqual(OperatorUiResultKind.Invalid, invalid.Kind);
        Assert.IsFalse(invalid.Message!.Contains("cannot roll back", StringComparison.Ordinal));
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, denied.Kind);
    }

    [TestMethod]
    public async Task RevisionDetailAndPreview_CompileAgainstTheCurrentConfigurationWithoutWritingAsync()
    {
        var registry = ProcessingGraphPagesTests.Registry();
        var pipeline = new CapturePipelineConfig([new CaptureProcessingStepConfig("Preview", "preview", 10, null, ["$raw"], Enabled: true)]);
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var source = OptionSource(pipeline, registry.Revisions.Single(row => row.RevisionId == "rev-validated"));
        operations.Setup(value => value.ReadRevisionSourceAsync("rev-validated", It.IsAny<CancellationToken>())).ReturnsAsync(source);
        operations.Setup(value => value.ReadRevisionSourceAsync("rev-missing", It.IsAny<CancellationToken>())).ReturnsAsync((ProcessingGraphRevisionSource?)null);
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        CameraModuleConfig? compiled = null;
        factory.Setup(value => value.PreviewRetainedPlan(It.IsAny<CameraModuleConfig>()))
            .Returns<CameraModuleConfig>(config =>
            {
                compiled = config;
                return new CaptureProcessingPlanPreview(config.Pipeline.SchemaVersion, config.Pipeline.DependencyPolicy, new string('D', 64), new string('E', 64), [], []);
            });
        factory.Setup(value => value.PreviewPlan(It.IsAny<CameraModuleConfig>()))
            .Returns<CameraModuleConfig>(config =>
            {
                compiled = config;
                return new CaptureProcessingPlanPreview(config.Pipeline.SchemaVersion, config.Pipeline.DependencyPolicy, new string('D', 64), new string('E', 64), [], []);
            });
        var service = CreateService(operations.Object, authorized: true, factory.Object);

        var detail = await service.GetRevisionDetailAsync("rev-validated", CancellationToken.None).ConfigureAwait(false);
        var missing = await service.GetRevisionDetailAsync("rev-missing", CancellationToken.None).ConfigureAwait(false);
        var preview = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(detail.IsSuccess, detail.Message);
        Assert.AreSame(pipeline, detail.Value!.Pipeline);
        Assert.AreSame(source.NodeVersions, detail.Value.NodeVersions);
        operations.Verify(value => value.ReadRevisionSourceAsync("rev-validated", It.IsAny<CancellationToken>()), Times.Once);
        Assert.IsNotNull(detail.Value.Plan);
        Assert.AreSame(pipeline, compiled!.Pipeline);
        Assert.AreEqual("test-agent", compiled.AgentId);
        Assert.AreEqual(OperatorUiResultKind.NotFound, missing.Kind);
        Assert.IsTrue(preview.IsSuccess);
        factory.Verify(value => value.PreviewRetainedPlan(It.IsAny<CameraModuleConfig>()), Times.Once);
        factory.Verify(value => value.PreviewPlan(It.IsAny<CameraModuleConfig>()), Times.Once);
        operations.Verify(value => value.CreateRevisionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CapturePipelineConfig>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        factory.Setup(value => value.PreviewPlan(It.IsAny<CameraModuleConfig>())).Throws(new InvalidOperationException("dependency cycle at /private/path"));
        var invalid = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Invalid, invalid.Kind);
        Assert.AreEqual("The desired graph contains a dependency cycle.", invalid.Message);
    }

    [TestMethod]
    [DataRow("ScenePresentationLayer")]
    [DataRow("SceneStylePresentationLayerV1")]
    public async Task RevisionDetailCompilesRetainedPlexRegularGraphWithDisabledDeepSkyLabelsWhileProposalsRemainRejected(string alias)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retained-plex-detail");
        try
        {
            const string overlayJson = """{ "includeDeepSkyLayer": true, "deepSkyLabels": false, "deepSkyFont": "PlexRegular" }""";
            using var provider = ProcessingGraphOperationsTests.CreateRemainingOptionsProvider(root);
            var pipeline = new CapturePipelineConfig(
            [
                new("ProjectedScene", "scene", 10, null, ["$raw"], Enabled: true),
                new(alias, "overlay", 20, JsonDocument.Parse(overlayJson).RootElement.Clone(), ["scene"], Enabled: true)
            ]);
            var config = ProcessingGraphOperationsTests.CreateProjectedSceneConfiguration() with
            {
                Pipeline = pipeline
            };
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var initial = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);

            var accessor = new CameraAgentConfigurationAccessor();
            accessor.SetConfiguration(config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "owner-id"),
                new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)
            ], Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(auth => auth.AuthorizeAsync(user, null, It.IsAny<string>()))
                .ReturnsAsync(AuthorizationResult.Success());
            var service = new CameraAgentProcessingGraphUiService(
                new StubAuthenticationStateProvider(user),
                authorization.Object,
                operations,
                factory,
                accessor,
                null,
                new ProcessingExecutionPagesTests.FixedTimeProvider(Now),
                NullLogger<CameraAgentProcessingGraphUiService>.Instance);

            var detail = await service.GetRevisionDetailAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(detail.IsSuccess, detail.Message);
            Assert.IsNotNull(detail.Value!.Plan, $"Retained {alias} revision with PlexRegular and deepSkyLabels=false must compile on Graph Revision Details; failure={detail.Value.PlanFailure}");
            Assert.IsNull(detail.Value.PlanFailure);

            using var context = new BunitContext();
            context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(service);
            var cut = context.Render<ProcessingGraphDetailPage>(parameters => parameters
                .Add(static page => page.RevisionId, initial.ActiveRevisionId));
            cut.WaitForElement(".definition-list");
            StringAssert.Contains(cut.Markup, "Effective graph", StringComparison.Ordinal);
            Assert.IsFalse(cut.Markup.Contains("does not compile today", StringComparison.Ordinal),
                $"Graph Revision Details must not reject retained {alias} PlexRegular graph.");

            // New proposals with active legacy PlexRegular remain rejected at both the UI service and factory proposal boundary.
            var proposedPreview = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);
            var proposedCreate = await service.CreateRevisionAsync("proposed", "2", pipeline, "prop-key", null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, proposedPreview.Kind);
            Assert.AreEqual(OperatorUiResultKind.Invalid, proposedCreate.Kind);
            StringAssert.Contains(proposedPreview.Message!, "processing.options.not-allowed", StringComparison.Ordinal);
            StringAssert.Contains(proposedCreate.Message!, "processing.options.not-allowed", StringComparison.Ordinal);
            Assert.ThrowsExactly<ValidationException>(() => factory.PreviewPlan(config));
            Assert.IsNotNull(factory.PreviewRetainedPlan(config));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RetainedQuotedNumberAllowanceRejectsAddedRenamedAndEditedStepsWhileAllowingUntouchedSourceStep()
    {
        var manifestQuoted12 = JsonDocument.Parse("""{"layers":[{"kind":"scene-constellations","enabled":false,"zOrder":"12"}]}""").RootElement.Clone();
        var manifestEdited = JsonDocument.Parse("""{"layers":[{"kind":"scene-constellations","enabled":true,"zOrder":"12"}]}""").RootElement.Clone();
        var jpeg85 = JsonDocument.Parse("""{"jpegQuality":85}""").RootElement.Clone();
        var jpeg92 = JsonDocument.Parse("""{"jpegQuality":92}""").RootElement.Clone();
        var sourcePipeline = new CapturePipelineConfig(
        [
            new("JpegEncoding", "jpeg", 10, jpeg85, ["$raw"], Enabled: true),
            new("OverlayManifest", "manifest", 20, manifestQuoted12, ["jpeg"], Enabled: true)
        ]);

        // Positive control: untouched source step passes PreviewAsync and CreateRevisionAsync when sourceRevisionId is supplied.
        var untouchedCandidate = new CapturePipelineConfig(
        [
            new("JpegEncoding", "jpeg", 10, jpeg92, ["$raw"], Enabled: true),
            new("OverlayManifest", "manifest", 20, manifestQuoted12, ["jpeg"], Enabled: true)
        ]);
        var positiveOps = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var source = OptionSource(sourcePipeline);
        positiveOps.Setup(value => value.ReadRevisionSourceAsync("rev-source", It.IsAny<CancellationToken>()))
            .ReturnsAsync(source);
        positiveOps.Setup(value => value.CreateRevisionFromSourceAsync("draft", "2", untouchedCandidate, source.NodeVersions, "create-ok", "owner-id", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessingGraphRevisionState("rev-new", "draft", "2", ProcessingGraphRevisionLifecycle.Draft,
                new string('A', 64), new string('B', 64), new string('C', 64), Now, null, null, null));
        var positiveFactory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        positiveFactory.Setup(value => value.PreviewPlan(It.Is<CameraModuleConfig>(cfg => cfg.Pipeline == untouchedCandidate)))
            .Returns(new CaptureProcessingPlanPreview(untouchedCandidate.SchemaVersion, untouchedCandidate.DependencyPolicy, new string('D', 64), new string('E', 64), [], []) { NodeVersions = source.NodeVersions });
        var positiveService = CreateService(positiveOps.Object, authorized: true, positiveFactory.Object);
        Assert.IsTrue((await positiveService.PreviewAsync(untouchedCandidate, "rev-source", CancellationToken.None).ConfigureAwait(false)).IsSuccess);
        Assert.IsTrue((await positiveService.CreateRevisionAsync("draft", "2", untouchedCandidate, "create-ok", null, "rev-source", CancellationToken.None).ConfigureAwait(false)).IsSuccess);

        // Negative cases: newly added, renamed, or edited step carrying a quoted number must all be rejected even with sourceRevisionId.
        var negativeCases = new (string Label, CapturePipelineConfig Candidate)[]
        {
            ("added", new CapturePipelineConfig(
            [
                new("JpegEncoding", "jpeg", 10, jpeg85, ["$raw"], Enabled: true),
                new("OverlayManifest", "manifest", 20, manifestQuoted12, ["jpeg"], Enabled: true),
                new("OverlayManifest", "manifest-added", 30, manifestQuoted12, ["jpeg"], Enabled: true)
            ])),
            ("renamed", new CapturePipelineConfig(
            [
                new("JpegEncoding", "jpeg", 10, jpeg85, ["$raw"], Enabled: true),
                new("OverlayManifest", "manifest-renamed", 20, manifestQuoted12, ["jpeg"], Enabled: true)
            ])),
            ("edited", new CapturePipelineConfig(
            [
                new("JpegEncoding", "jpeg", 10, jpeg85, ["$raw"], Enabled: true),
                new("OverlayManifest", "manifest", 20, manifestEdited, ["jpeg"], Enabled: true)
            ]))
        };

        foreach (var (label, candidate) in negativeCases)
        {
            var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
            operations.Setup(value => value.ReadRevisionSourceAsync("rev-source", It.IsAny<CancellationToken>()))
                .ReturnsAsync(OptionSource(sourcePipeline));
            var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
            var service = CreateService(operations.Object, authorized: true, factory.Object);

            var preview = await service.PreviewAsync(candidate, "rev-source", CancellationToken.None).ConfigureAwait(false);
            var created = await service.CreateRevisionAsync("draft", "2", candidate, $"create-{label}", null, "rev-source", CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OperatorUiResultKind.Invalid, preview.Kind, $"{label}: preview should fail");
            Assert.AreEqual(OperatorUiResultKind.Invalid, created.Kind, $"{label}: create should fail");
            StringAssert.Contains(preview.Message!, "processing.options.wrong-type", StringComparison.Ordinal, label);
            StringAssert.Contains(created.Message!, "processing.options.wrong-type", StringComparison.Ordinal, label);
            factory.VerifyNoOtherCalls();
            operations.Verify(value => value.CreateRevisionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CapturePipelineConfig>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [TestMethod]
    public async Task RetainedQuotedNumberAllowanceRejectsTypeChangedStepWithSameIdAndIdenticalOptions()
    {
        var quotedOptions = JsonDocument.Parse("""{"asinhStrength":"4"}""").RootElement.Clone();
        var sourcePipeline = new CapturePipelineConfig(
        [
            new("CombinedPreview", "preview", 10, quotedOptions, ["$raw"], Enabled: true)
        ]);
        var typeChangedCandidate = new CapturePipelineConfig(
        [
            new("CalibratedPreview", "preview", 10, quotedOptions, ["$raw"], Enabled: true)
        ]);

        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        operations.Setup(value => value.ReadRevisionSourceAsync("rev-source", It.IsAny<CancellationToken>()))
            .ReturnsAsync(OptionSource(sourcePipeline));
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        var service = CreateService(operations.Object, authorized: true, factory.Object);

        var preview = await service.PreviewAsync(typeChangedCandidate, "rev-source", CancellationToken.None).ConfigureAwait(false);
        var created = await service.CreateRevisionAsync("draft", "2", typeChangedCandidate, "create-type-changed", null, "rev-source", CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Invalid, preview.Kind);
        Assert.AreEqual(OperatorUiResultKind.Invalid, created.Kind);
        StringAssert.Contains(preview.Message!, "processing.options.wrong-type", StringComparison.Ordinal);
        StringAssert.Contains(created.Message!, "processing.options.wrong-type", StringComparison.Ordinal);
        factory.VerifyNoOtherCalls();
        operations.Verify(value => value.CreateRevisionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CapturePipelineConfig>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [DataRow("None", "CalibrationLibrary", false, "reference-calibration-linear16-v2")]
    [DataRow("CalibrationLibrary", "None", false, "linear-normalization-none-v1")]
    [DataRow("CalibrationLibrary", "None", true, "linear-normalization-none-v1")]
    public async Task RetainedCalibrationStrategyEditOrResetPreviewsAndSaves(
        string storedStrategy, string selectedStrategy, bool reset, string selectedProducer)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-calibration-strategy-ui");
        try
        {
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var config = ProcessingGraphOperationsTests.CreateCalibrationStrategyConfiguration(storedStrategy);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var service = CreateService(operations, true, provider.GetRequiredService<ICaptureProcessingPipelineFactory>(), configuration: config);
            var initial = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            var snapshot = await operations.ReadRevisionSnapshotAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            var source = (await operations.ReadRevisionSourceAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false))!;

            var draft = ProcessingGraphDraftModel.FromPipeline(source.Pipeline, source.State.RevisionId, "calibration", "2", source.NodeVersions);
            var form = draft.Nodes.Single(static node => node.Id == "calibration").OptionsForm!;
            Assert.AreEqual(storedStrategy, form.Get("strategy"));
            if (reset)
                form.ResetAllToDefaults();
            else
                form.Set("strategy", selectedStrategy);
            Assert.IsTrue(draft.TryBuild(out var candidate, out var errors), string.Join(' ', errors));

            var preview = await service.PreviewAsync(candidate, source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(preview.IsSuccess, preview.Message);
            Assert.AreEqual(selectedProducer, preview.Value!.NodeVersions!.Find(candidate.Steps[0]));
            Assert.AreEqual(source.NodeVersions.Find(candidate.Steps[1]), preview.Value.NodeVersions.Find(candidate.Steps[1]));
            var saved = await service.CreateRevisionAsync(draft.Name, draft.Revision, candidate, "strategy-edit", null,
                source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(saved.IsSuccess, saved.Message);
            var result = (await operations.ReadRevisionSourceAsync(saved.Value!.RevisionId, CancellationToken.None).ConfigureAwait(false))!;
            Assert.AreEqual(selectedProducer, result.NodeVersions.Find(candidate.Steps[0]));
            Assert.AreEqual(source.NodeVersions.Find(candidate.Steps[1]), result.NodeVersions.Find(candidate.Steps[1]));
            Assert.AreEqual(selectedStrategy, result.Pipeline.Steps[0].Options!.Value.GetProperty("Strategy").GetString());
            Assert.AreEqual(17, result.Pipeline.Steps[0].Options!.Value.GetProperty("future").GetProperty("keep").GetInt32());
            var retained = await operations.ReadRevisionSnapshotAsync(source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(snapshot.PipelineJson, retained.PipelineJson);
            CollectionAssert.AreEqual(snapshot.DefinitionJson, retained.DefinitionJson);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task UnrecognizedRetainedCalibrationIsReadOnlyAndRejectsStrategyChangeOnPreviewAndSave()
    {
        const string unrecognized = "legacy-calibration-v0";
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-calibration-drift-ui");
        try
        {
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var config = ProcessingGraphOperationsTests.CreateCalibrationStrategyConfiguration("None");
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var service = CreateService(operations, true, provider.GetRequiredService<ICaptureProcessingPipelineFactory>(), configuration: config);
            var initial = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            var snapshot = await operations.ReadRevisionSnapshotAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            await ProcessingGraphOperationsTests.ReplaceStoredCalibrationPinAsync(root, snapshot, unrecognized).ConfigureAwait(false);

            var detail = await service.GetRevisionDetailAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(detail.IsSuccess, detail.Message);
            var draft = ProcessingGraphDraftModel.FromPipeline(detail.Value!.Pipeline, initial.ActiveRevisionId, "calibration", "2", detail.Value.NodeVersions);
            var calibration = draft.Nodes.Single(static node => node.Id == "calibration");
            Assert.AreEqual(unrecognized, calibration.StoredStepVersion);
            Assert.IsNull(calibration.OptionsForm);

            var candidate = ProcessingGraphOperationsTests.CreateCalibrationStrategyConfiguration("CalibrationLibrary").Pipeline;
            var preview = await service.PreviewAsync(candidate, initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            var rejected = await service.CreateRevisionAsync(draft.Name, draft.Revision, candidate, "reject-drift", null,
                initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, preview.Kind);
            Assert.AreEqual(OperatorUiResultKind.Invalid, rejected.Kind);
            Assert.AreEqual(preview.Message, rejected.Message);
            StringAssert.Contains(preview.Message!, unrecognized, StringComparison.Ordinal);
            StringAssert.Contains(preview.Message!, CalibrationOptionDescriptors.References.StepVersion, StringComparison.Ordinal);
            Assert.HasCount(initial.Revisions.Count, (await operations.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false)).Revisions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("+6")]
    [DataRow("+2.5")]
    public async Task RevisionDetailAndRetainedDraftCompileAndPreserveLeadingPlusQuotedDecimalOptions(string quotedMagnitude)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retained-plus-decimal");
        try
        {
            var sceneLayerJson = $$"""{ "maximumLabelMagnitude": "{{quotedMagnitude}}", "future": 1e+02 }""";
            using var provider = ProcessingGraphOperationsTests.CreateRemainingOptionsProvider(root);
            var pipeline = new CapturePipelineConfig(
            [
                new("ProjectedScene", "scene", 10, null, ["$raw"], Enabled: true),
                new("ScenePresentationLayer", "scene-layer", 20, JsonDocument.Parse(sceneLayerJson).RootElement.Clone(), ["scene"], Enabled: true)
            ]);
            var config = ProcessingGraphOperationsTests.CreateProjectedSceneConfiguration() with
            {
                Pipeline = pipeline
            };
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var initial = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            var storedInitialPipeline = await operations.ReadRevisionPipelineAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            var storedInitialOptions = storedInitialPipeline!.Steps.Single(static step => step.Id == "scene-layer").Options!.Value;
            var storedInitialRaw = storedInitialOptions.GetRawText();
            var storedMagnitude = storedInitialOptions.GetProperty("maximumLabelMagnitude");
            Assert.AreEqual(JsonValueKind.String, storedMagnitude.ValueKind);
            Assert.AreEqual(quotedMagnitude, storedMagnitude.GetString());

            var accessor = new CameraAgentConfigurationAccessor();
            accessor.SetConfiguration(config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "owner-id"),
                new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)
            ], Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(auth => auth.AuthorizeAsync(user, null, It.IsAny<string>()))
                .ReturnsAsync(AuthorizationResult.Success());
            var service = new CameraAgentProcessingGraphUiService(
                new StubAuthenticationStateProvider(user),
                authorization.Object,
                operations,
                factory,
                accessor,
                null,
                new ProcessingExecutionPagesTests.FixedTimeProvider(Now),
                NullLogger<CameraAgentProcessingGraphUiService>.Instance);

            var detail = await service.GetRevisionDetailAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(detail.IsSuccess, detail.Message);
            Assert.IsNotNull(detail.Value!.Plan, $"Retained revision with maximumLabelMagnitude='{quotedMagnitude}' must compile on Graph Revision Details; failure={detail.Value.PlanFailure}");
            Assert.IsNull(detail.Value.PlanFailure);

            using var context = new BunitContext();
            context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(service);
            var cut = context.Render<ProcessingGraphDetailPage>(parameters => parameters
                .Add(static page => page.RevisionId, initial.ActiveRevisionId));
            cut.WaitForElement(".definition-list");
            StringAssert.Contains(cut.Markup, "Effective graph", StringComparison.Ordinal);
            Assert.IsFalse(cut.Markup.Contains("does not compile today", StringComparison.Ordinal));

            // Strict mode without sourceRevisionId still rejects the quoted decimal token.
            var strictPreview = await service.PreviewAsync(storedInitialPipeline, CancellationToken.None).ConfigureAwait(false);
            var strictCreate = await service.CreateRevisionAsync("strict", "2", storedInitialPipeline, "strict-key", null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, strictPreview.Kind);
            Assert.AreEqual(OperatorUiResultKind.Invalid, strictCreate.Kind);
            StringAssert.Contains(strictPreview.Message!, "processing.options.wrong-type", StringComparison.Ordinal);
            StringAssert.Contains(strictCreate.Message!, "processing.options.wrong-type", StringComparison.Ordinal);

            // Retained draft preview and save with sourceRevisionId preserve the untouched quoted decimal step byte-for-byte.
            var retainedPreview = await service.PreviewAsync(storedInitialPipeline, initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(retainedPreview.IsSuccess, retainedPreview.Message);
            var retainedCreated = await service.CreateRevisionAsync("retained", "2", storedInitialPipeline, "retained-key", null, initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(retainedCreated.IsSuccess, retainedCreated.Message);
            var savedPipeline = await operations.ReadRevisionPipelineAsync(retainedCreated.Value!.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(storedInitialRaw, savedPipeline!.Steps.Single(static step => step.Id == "scene-layer").Options!.Value.GetRawText());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RevisionDetailAndRetainedDraftRejectTrailingNulQuotedDecimalWithWrongType()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retained-nul-decimal");
        try
        {
            using var provider = ProcessingGraphOperationsTests.CreateRemainingOptionsProvider(root);
            var validPipeline = new CapturePipelineConfig(
            [
                new("ProjectedScene", "scene", 10, null, ["$raw"], Enabled: true),
                new("ScenePresentationLayer", "scene-layer", 20,
                    JsonDocument.Parse("""{"maximumLabelMagnitude":"+1.5"}""").RootElement.Clone(), ["scene"], Enabled: true)
            ]);
            var config = ProcessingGraphOperationsTests.CreateProjectedSceneConfiguration() with
            {
                Pipeline = validPipeline
            };
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var store = provider.GetRequiredService<SqliteCaptureProcessingStore>();
            var initial = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            var baselineSnapshot = await operations.ReadRevisionSnapshotAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);

            var nulOptions = JsonDocument.Parse("""{"maximumLabelMagnitude":"+1.5\u0000"}""").RootElement.Clone();
            var nulPipeline = new CapturePipelineConfig(
            [
                new("ProjectedScene", "scene", 10, null, ["$raw"], Enabled: true),
                new("ScenePresentationLayer", "scene-layer", 20, nulOptions, ["scene"], Enabled: true)
            ]);
            var nulPipelineText = System.Text.Encoding.UTF8.GetString(baselineSnapshot.PipelineJson)
                .Replace("\"\\u002B1.5\"", "\"+1.5\\u0000\"", StringComparison.Ordinal);
            Assert.AreNotEqual(System.Text.Encoding.UTF8.GetString(baselineSnapshot.PipelineJson), nulPipelineText);
            var nulSnapshot = baselineSnapshot with
            {
                State = baselineSnapshot.State with
                {
                    RevisionId = new string('a', 64),
                    Name = "retained-nul-decimal",
                    Revision = "1",
                    Lifecycle = ProcessingGraphRevisionLifecycle.Draft,
                    DefinitionIdentitySha256 = new string('1', 64),
                    SharedPlanIdentitySha256 = new string('2', 64),
                    LocalPlanIdentitySha256 = new string('3', 64)
                },
                Pipeline = nulPipeline,
                PipelineJson = System.Text.Encoding.UTF8.GetBytes(nulPipelineText)
            };
            var seeded = await store.InsertNamedRevisionAsync(
                nulSnapshot, "seed-retained-nul-decimal", "owner-id", null, CancellationToken.None).ConfigureAwait(false);
            var storedNulPipeline = await operations.ReadRevisionPipelineAsync(seeded.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(storedNulPipeline);
            Assert.AreEqual("+1.5\0",
                storedNulPipeline.Steps.Single(static step => step.Id == "scene-layer").Options!.Value
                    .GetProperty("maximumLabelMagnitude").GetString());

            var accessor = new CameraAgentConfigurationAccessor();
            accessor.SetConfiguration(config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "owner-id"),
                new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)
            ], Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(auth => auth.AuthorizeAsync(user, null, It.IsAny<string>()))
                .ReturnsAsync(AuthorizationResult.Success());
            var service = new CameraAgentProcessingGraphUiService(
                new StubAuthenticationStateProvider(user),
                authorization.Object,
                operations,
                factory,
                accessor,
                null,
                new ProcessingExecutionPagesTests.FixedTimeProvider(Now),
                NullLogger<CameraAgentProcessingGraphUiService>.Instance);

            var detail = await service.GetRevisionDetailAsync(seeded.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(detail.IsSuccess, detail.Message);
            Assert.IsNull(detail.Value!.Plan);
            Assert.IsNotNull(detail.Value.PlanFailure);
            StringAssert.Contains(detail.Value.PlanFailure, "processing.options.wrong-type", StringComparison.Ordinal);
            StringAssert.Contains(detail.Value.PlanFailure, "steps[1].options.maximumLabelMagnitude", StringComparison.Ordinal);

            var retainedPreview = await service.PreviewAsync(storedNulPipeline, seeded.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, retainedPreview.Kind);
            StringAssert.Contains(retainedPreview.Message!, "processing.options.wrong-type", StringComparison.Ordinal);
            StringAssert.Contains(retainedPreview.Message!, "steps[1].options.maximumLabelMagnitude", StringComparison.Ordinal);

            var retainedCreate = await service.CreateRevisionAsync(
                "nul-draft", "2", storedNulPipeline, "nul-create-key", null, seeded.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, retainedCreate.Kind);
            StringAssert.Contains(retainedCreate.Message!, "processing.options.wrong-type", StringComparison.Ordinal);
            StringAssert.Contains(retainedCreate.Message!, "steps[1].options.maximumLabelMagnitude", StringComparison.Ordinal);

            var registry = await operations.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(registry.Revisions.Any(static revision => revision.Name == "nul-draft"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("ScenePresentationLayer", "{\"constellationLineThickness\":0}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"constellationLineThickness\":\"2\"}", "processing.options.wrong-type")]
    [DataRow("ScenePresentationLayer", "{\"constellationLineRed\":256}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"constellationLineRed\":96,\"CONSTELLATIONLINERED\":96}", "processing.options.duplicate-member")]
    [DataRow("ProjectedScene", "{\"maximumMagnitude\":-30.01}", "processing.options.out-of-range")]
    [DataRow("ProjectedScene", "{\"maximumMagnitude\":30.01}", "processing.options.out-of-range")]
    [DataRow("ProjectedScene", "{\"maximumResults\":0}", "processing.options.out-of-range")]
    [DataRow("ProjectedScene", "{\"maximumResults\":\"1\"}", "processing.options.wrong-type")]
    [DataRow("ProjectedScene", "{\"includeConstellationEndpointStars\":null}", "processing.options.wrong-type")]
    [DataRow("ProjectedScene", "{\"maximumResults\":1,\"MAXIMUMRESULTS\":1}", "processing.options.duplicate-member")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":0}", "processing.options.out-of-range")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":16385}", "processing.options.out-of-range")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":1.5}", "processing.options.wrong-type")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":1e400}", "processing.options.wrong-type")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":\"4\"}", "processing.options.wrong-type")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":true}", "processing.options.wrong-type")]
    [DataRow("JpegEncoding", "{\"MaximumDimension\":null,\"maximumDimension\":4}", "processing.options.duplicate-member")]
    [DataRow("ScenePresentationLayer", "{\"markerValue\":256}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"labelValue\":-1}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"imageCircleValue\":true}", "processing.options.wrong-type")]
    [DataRow("ScenePresentationLayer", "{\"cardinalValue\":1.5}", "processing.options.wrong-type")]
    [DataRow("EnvironmentPresentationLayer", "{\"environmentalKinds\":[999]}", "processing.options.wrong-type")]
    [DataRow("EnvironmentPresentationLayer", "{\"environmentalKinds\":[\"Unknown\"]}", "processing.options.wrong-type")]
    [DataRow("EnvironmentPresentationLayer", "{\"value\":1e400}", "processing.options.wrong-type")]
    [DataRow("EnvironmentPresentationLayer", "{\"Value\":null,\"value\":0}", "processing.options.duplicate-member")]
    [DataRow("ScenePresentationLayer", "{\"markerValue\":-0}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"labelValue\":-0}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"imageCircleValue\":-0}", "processing.options.out-of-range")]
    [DataRow("ScenePresentationLayer", "{\"cardinalValue\":-0}", "processing.options.out-of-range")]
    [DataRow("EnvironmentPresentationLayer", "{\"value\":-0}", "processing.options.out-of-range")]
    [DataRow("SceneStylePresentationLayerV1", "{\"pointGlyph\":\"star\"}", "processing.options.not-allowed")]
    [DataRow("SceneStylePresentationLayerV1", "{\"labelFont\":\"PlexBold\"}", "processing.options.not-allowed")]
    [DataRow("SceneStylePresentationLayerV1", "{\"markerBlue\":256}", "processing.options.out-of-range")]
    [DataRow("SceneStylePresentationLayerV1", "{\"pointGlyph\":\"Circle\",\"PointGlyph\":\"Crosshair\"}", "processing.options.duplicate-member")]
    public async Task TypedOptions_PreviewAndCreateRejectInvalidValuesBeforeCompilationOrStorage(string alias, string json, string code)
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        var service = CreateService(operations.Object, authorized: true, factory.Object);
        var pipeline = new CapturePipelineConfig([new CaptureProcessingStepConfig(alias, "scene",
            Options: JsonDocument.Parse(json).RootElement.Clone(), DependsOn: ["$raw"], Enabled: false)]);

        var preview = await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false);
        var created = await service.CreateRevisionAsync("sky", "2", pipeline, "create", null, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Invalid, preview.Kind);
        Assert.AreEqual(OperatorUiResultKind.Invalid, created.Kind);
        Assert.AreEqual(preview.Message, created.Message);
        StringAssert.Contains(preview.Message!, code, StringComparison.Ordinal);
        StringAssert.Contains(preview.Message!, "steps[0].options", StringComparison.Ordinal);
        operations.VerifyNoOtherCalls();
        factory.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("ProjectedScene", "{\"maximumMagnitude\":2,\"maximumResults\":1,\"includeConstellationEndpointStars\":true}")]
    [DataRow("JpegEncoding", "{\"maximumDimension\":4}")]
    [DataRow("ScenePresentationLayer", "{\"markerValue\":0,\"labelValue\":255}")]
    [DataRow("EnvironmentPresentationLayer", "{\"environmentalKinds\":[\"WindDirection\"]}")]
    [DataRow("EnvironmentPresentationLayer", "{\"value\":null}")]
    [DataRow("SceneStylePresentationLayerV1", "{\"labelFont\":\"PlexRegular\",\"pointGlyph\":\"Crosshair\"}")]
    public async Task TypedDraftPreviewAndCreateRequireAuthorization(string alias, string json)
    {
        var operations = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
        var service = CreateService(operations.Object, authorized: false, factory.Object);
        var pipeline = new CapturePipelineConfig([new(alias, "scene", Options:
            JsonSerializer.Deserialize<JsonElement>(json), DependsOn: ["$raw"])]);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, (await service.PreviewAsync(pipeline, CancellationToken.None).ConfigureAwait(false)).Kind);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, (await service.CreateRevisionAsync("query", "2", pipeline, "create", null, CancellationToken.None).ConfigureAwait(false)).Kind);
        operations.VerifyNoOtherCalls();
        factory.VerifyNoOtherCalls();
    }

    private static ProcessingGraphRevisionSource OptionSource(CapturePipelineConfig pipeline, ProcessingGraphRevisionState? state = null)
        => new(state ?? ProcessingGraphPagesTests.Registry().Revisions[0], pipeline, new(JsonSerializer.SerializeToElement(new
        {
            nodes = pipeline.Steps.Select(step => new
            {
                id = step.Id,
                stepAlias = step.Type,
                stepVersion = ProcessingNodeOptionsForm.DescriptorFor(step.Type, step.Options)!.StepVersion
            })
        })));

    internal static CameraAgentProcessingGraphUiService CreateService(IProcessingGraphOperations operations, bool authorized,
        ICaptureProcessingPipelineFactory? factory = null, bool centered = false, IRegionalStellarVisibilityRunReader? regionalReader = null,
        CameraModuleConfig? configuration = null)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "owner-id"),
            new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)
        ], Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme));
        var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
        authorization.Setup(service => service.AuthorizeAsync(user, null, It.IsAny<string>()))
            .ReturnsAsync(authorized ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        var profile = SchedulePageTests.Profile();
        var accessor = new HVO.SkyMonitor.CameraAgent.Common.Configuration.CameraAgentConfigurationAccessor();
        accessor.SetConfiguration(configuration ?? new CameraModuleConfig(
            new ObservatoryLocation(0, 0, 0, "UTC"), profile.Module, profile.Rig, CapturePipelineConfig.Empty, AgentId: "test-agent")
        {
            Schedule = profile.Schedule,
            CenteredExposure = centered ? new("fixture-camera", CenteredExposureProfile.CurrentExecutionVersion) : null
        });
        return new CameraAgentProcessingGraphUiService(
            new StubAuthenticationStateProvider(user),
            authorization.Object,
            operations,
            factory ?? Mock.Of<ICaptureProcessingPipelineFactory>(),
            accessor,
            null,
            new ProcessingExecutionPagesTests.FixedTimeProvider(Now),
            NullLogger<CameraAgentProcessingGraphUiService>.Instance,
            regionalVisibilityReader: regionalReader);
    }

    private sealed class StubAuthenticationStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }
}
