using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Automation;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class AutomationsPageCustomScriptReconciliationTests
{
    private const string ScriptTarget = "registered.digest";
    private const string ProtectedPath = "/protected/fixture/credentials.json";
    private const string SyntheticCredential = "fixture-credential-value";

    [TestMethod]
    public async Task DisabledAdapterHidesScriptChoiceAndLeavesThePredefinedWizardUsable()
    {
        var script = new CustomScriptTaskAdapter(Options.Create(new CustomScriptOptions()));
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();

        await OpenEditorAsync(page, "daily", "Daily image").ConfigureAwait(false);
        Assert.IsEmpty(page.FindAll("#automation-task option[value=CustomScript]"));
        Assert.Contains("Custom scripts are disabled", page.Find("dialog").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("script.disabled", page.Find("dialog").TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll("#automation-script-step"));
        await ChangeAsync(page, "task", nameof(LocalAutomationTaskKind.StillImageGeneration)).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.IsNotNull(page.Find("#automation-source-window"));
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.Contains("Next run / earliest final", page.Find("#automation-window-preview").TextContent, StringComparison.Ordinal);
        await ConfirmAsync(page).ConfigureAwait(false);

        var rejected = await fixture.Service.SaveAsync(ScriptControlsFixture.Save(), CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Invalid, rejected.Kind);
        var saved = (await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(LocalAutomationTaskKind.StillImageGeneration, saved.Definition.TaskKind);
        Assert.AreEqual(LocalAutomationSourceWindowKind.SunriseDay, saved.Definition.SourceWindow!.Kind);
    }

    [TestMethod]
    public async Task ChangingTaskKindsClearsTheOtherWizardStepsAndSavesOnlyScriptConfiguration()
    {
        var script = RegisteredScript();
        script.Epoch = now => now.AddSeconds(30);
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();

        await OpenEditorAsync(page, "script", "Operator check").ConfigureAwait(false);
        Assert.HasCount(1, page.FindAll("#automation-task option[value=CustomScript]:not([disabled])"));
        await ChangeAsync(page, "task", nameof(LocalAutomationTaskKind.StillImageGeneration)).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.IsNotNull(page.Find("#automation-window-preview"));
        await ClickAsync(page, "cancel").ConfigureAwait(false);
        await ClickAsync(page, "back-task").ConfigureAwait(false);

        await ChangeAsync(page, "task", nameof(LocalAutomationTaskKind.CustomScript)).ConfigureAwait(false);
        Assert.IsEmpty(page.FindAll("#automation-target, #automation-interval, #automation-source-window, #automation-source-selection"));
        Assert.AreEqual("Periodic", page.Find("#automation-trigger option").GetAttribute("value"));
        Assert.HasCount(1, page.FindAll("#automation-trigger option"));
        await ClickAsync(page, "save").ConfigureAwait(false);
        var scriptStep = page.Find("#automation-script-step");
        Assert.Contains(ScriptTarget, scriptStep.TextContent, StringComparison.Ordinal);
        Assert.Contains("pinned typed arguments", scriptStep.TextContent, StringComparison.Ordinal);
        Assert.Contains("records earlier elapsed occurrences as missed", scriptStep.TextContent, StringComparison.Ordinal);
        Assert.Contains("After a failure or interruption, the schedule continues with the next occurrence", scriptStep.TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(scriptStep.QuerySelectorAll("#automation-target, #automation-source-window, #automation-source-selection, #automation-settle"));

        await ClickAsync(page, "back-task").ConfigureAwait(false);
        await ChangeAsync(page, "task", nameof(LocalAutomationTaskKind.TimeLapseGeneration)).ConfigureAwait(false);
        Assert.IsNotNull(page.Find("#automation-target"));
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.IsNotNull(page.Find("#automation-source-window"));
        Assert.IsEmpty(page.FindAll("#automation-script-step, #automation-script-target"));
        await ClickAsync(page, "back-task").ConfigureAwait(false);
        await StartScriptStepAsync(page).ConfigureAwait(false);
        await ChangeAsync(page, "script-interval", "120").ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);

        Assert.Contains("2026-10-12 10:02:30", page.Find("[aria-label='Next run preview']").TextContent, StringComparison.Ordinal);
        Assert.Contains("Every 2 min", page.Find("dialog").TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll("#automation-window-preview"));
        Assert.DoesNotContain("Source period", page.Find("dialog").TextContent, StringComparison.Ordinal);
        Assert.IsEmpty((await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions);
        await ConfirmAsync(page).ConfigureAwait(false);

        var saved = (await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(LocalAutomationTaskKind.CustomScript, saved.Definition.TaskKind);
        Assert.AreEqual(ScriptTarget, saved.Definition.TaskTarget);
        Assert.AreEqual(120, saved.Definition.TriggerInterval);
        Assert.AreEqual(LocalAutomationTriggerKind.Periodic, saved.Definition.TriggerKind);
        Assert.AreEqual(fixture.Clock.GetUtcNow().AddSeconds(150), saved.NextRunUtc);
        Assert.IsNull(saved.Definition.SourceWindow);
    }

    [TestMethod]
    public async Task ScriptPreviewRejectsSourcePolicyAndAnUnregisteredTarget()
    {
        using var registry = MixedRegistry(RegisteredScript());
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var script = ScriptControlsFixture.Save();
        var withSource = script with { SourceWindow = AutomationWizardFixture.Request().SourceWindow };
        var wrongTarget = script with { TaskTarget = "test-rig" };
        foreach (var request in new[] { withSource, wrongTarget })
        {
            var result = await fixture.Service.PreviewScheduleAsync(request, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, result.Kind);
            Assert.IsNull(result.Value);
            Assert.AreEqual(OperatorUiResultKind.Invalid,
                (await fixture.Service.SaveAsync(request, CancellationToken.None).ConfigureAwait(false)).Kind);
        }
        var sourceChoices = await fixture.Service.GetSourceChoicesAsync(withSource with
        {
            TriggerKind = LocalAutomationTriggerKind.SourceWindowClosed,
            TriggerInterval = 1
        }, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Invalid, sourceChoices.Kind);
        Assert.IsEmpty((await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions);
    }

    [TestMethod]
    public async Task ScriptEditPreviewRefreshesAStaleRevisionAndKeepsTheRecordedSchedulePhase()
    {
        using var registry = MixedRegistry(RegisteredScript());
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var token = CancellationToken.None;
        var request = ScriptControlsFixture.Save();
        Assert.IsTrue((await fixture.Service.SaveAsync(request, token).ConfigureAwait(false)).IsSuccess);
        fixture.Clock.Advance(TimeSpan.FromSeconds(40));
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();
        await page.WaitForElement("#automation-edit-script:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ChangeAsync(page, "name", "Operator revision").ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);

        var concurrent = await fixture.Service.SaveAsync(request with
        {
            Name = "Concurrent revision",
            ExpectedVersion = 1,
            IdempotencyKey = "concurrent-edit"
        }, token).ConfigureAwait(false);
        Assert.IsTrue(concurrent.IsSuccess, concurrent.Message);
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.Contains("This automation changed since the page was read", page.Find("dialog [role=alert]").TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll("#automation-confirm"));

        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.Contains("2026-10-12 10:01:00", page.Find("[aria-label='Next run preview']").TextContent, StringComparison.Ordinal);
        await ConfirmAsync(page).ConfigureAwait(false);
        var saved = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(3L, saved.Version);
        Assert.AreEqual("Operator revision", saved.Definition.Name);
        Assert.AreEqual(fixture.Clock.GetUtcNow().AddSeconds(20), saved.NextRunUtc);
    }

    [TestMethod]
    public async Task ScriptPreviewFailureHidesCredentialsAndPathsThenAllowsRecovery()
    {
        var script = RegisteredScript();
        script.Epoch = _ => throw new IOException($"{ProtectedPath} {SyntheticCredential}");
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();

        await OpenEditorAsync(page, "script", "Operator check").ConfigureAwait(false);
        await StartScriptStepAsync(page).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);

        Assert.AreEqual("The automation preview is unavailable. Try again.", page.Find("dialog [role=alert]").TextContent.Trim());
        Assert.DoesNotContain(ProtectedPath, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticCredential, page.Markup, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll("#automation-confirm"));
        Assert.IsEmpty((await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions);
        script.Epoch = null;
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.IsNotNull(page.Find("[aria-label='Next run preview']"));
        await ConfirmAsync(page).ConfigureAwait(false);
        Assert.HasCount(1, (await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions);
    }

    [TestMethod]
    public async Task EditingWithAnAlreadyUnavailableAdapterShowsTheSandboxWarning()
    {
        var script = RegisteredScript();
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var token = CancellationToken.None;
        var original = (await fixture.Service.SaveAsync(ScriptControlsFixture.Save(), token).ConfigureAwait(false)).Value!.State.Definitions.Single();
        script.Descriptor = script.Descriptor with
        {
            Available = false,
            Targets = [],
            ScriptInvocations = [],
            UnavailableReason = $"{ProtectedPath} {SyntheticCredential}"
        };
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();

        await page.WaitForElement("#automation-edit-script:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);

        Assert.Contains("custom script sandbox is unavailable", page.Find("dialog [role=alert]").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("no longer registered", page.Find("dialog").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(ProtectedPath, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticCredential, page.Markup, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll("#automation-script-step, #automation-confirm"));
        var current = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(original.Version, current.Version);
        Assert.AreEqual(original.RevisionSha256, current.RevisionSha256);
    }

    [TestMethod]
    public async Task AdapterLossDuringRepairBlocksPreviewAndSaveWithAContentFreeMessage()
    {
        var script = RegisteredScript();
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var token = CancellationToken.None;
        var original = (await fixture.Service.SaveAsync(ScriptControlsFixture.Save(), token).ConfigureAwait(false)).Value!.State.Definitions.Single();
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();

        await page.WaitForElement("#automation-edit-script:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.IsNotNull(page.Find("#automation-script-step"));
        script.Descriptor = script.Descriptor with
        {
            Available = false,
            Targets = [],
            ScriptInvocations = [],
            UnavailableReason = $"{ProtectedPath} {SyntheticCredential}"
        };
        await ClickAsync(page, "save").ConfigureAwait(false);
        Assert.IsEmpty(page.FindAll("#automation-confirm"));
        Assert.Contains("custom script sandbox is unavailable", page.Find("dialog [role=alert]").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(ProtectedPath, page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticCredential, page.Markup, StringComparison.Ordinal);

        var current = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(original.Version, current.Version);
        Assert.AreEqual(original.RevisionSha256, current.RevisionSha256);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task PreviewAndConfirmationRevalidateTheScriptAndRefreshTheAvailableChoices(bool atConfirmation, bool invalidPackage)
    {
        const string replacement = "registered.replacement";
        var script = RegisteredScript();
        var registration = script.Descriptor.ScriptInvocations.Single();
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var token = CancellationToken.None;
        var result = await fixture.Service.SaveAsync(ScriptControlsFixture.Save(), token).ConfigureAwait(false);
        Assert.IsTrue(result.IsSuccess, result.Message);
        var original = result.Value!.State.Definitions.Single();
        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();

        await page.WaitForElement("#automation-edit-script:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ChangeAsync(page, "name", "Revised operator check").ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        if (atConfirmation)
        {
            await ClickAsync(page, "save").ConfigureAwait(false);
            Assert.IsNotNull(page.Find("[aria-label='Next run preview']"));
        }

        script.Descriptor = script.Descriptor with
        {
            Available = !invalidPackage,
            Targets = invalidPackage ? [] : [replacement],
            ScriptInvocations = invalidPackage ? [] : [registration with { Target = replacement }],
            UnavailableReason = invalidPackage ? CustomScriptSandboxPackage.InvalidReason : null
        };
        if (atConfirmation)
            await ConfirmAsync(page).ConfigureAwait(false);
        else
            await ClickAsync(page, "save").ConfigureAwait(false);

        Assert.IsEmpty(page.FindAll("[aria-label='Next run preview'], #automation-confirm"));
        var current = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(original.Version, current.Version);
        Assert.AreEqual(original.RevisionSha256, current.RevisionSha256);
        Assert.AreEqual(original.Definition, current.Definition);
        Assert.IsNull(current.NextRunUtc);

        var message = page.Find("dialog [role=alert]").TextContent;
        if (invalidPackage)
        {
            Assert.Contains("The packaged custom script tools could not be verified", message, StringComparison.Ordinal);
            Assert.DoesNotContain(CustomScriptSandboxPackage.InvalidReason, page.Markup, StringComparison.Ordinal);
            Assert.IsEmpty(page.FindAll("#automation-script-step, #automation-confirm"));
            return;
        }

        Assert.Contains("not a registered target", message, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll($"#automation-script-target option[value='{ScriptTarget}']"));
        await ChangeAsync(page, "script-target", replacement).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        await ConfirmAsync(page).ConfigureAwait(false);
        current = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(2L, current.Version);
        Assert.AreEqual(replacement, current.Definition.TaskTarget);
        Assert.AreEqual(original.RevisionSha256, current.History.Single(revision => revision.Version == 1).RevisionSha256);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RejectedScriptEditStillReportsAConcurrentRevisionWhenRetried(bool atConfirmation)
    {
        const string replacement = "registered.replacement";
        var script = RegisteredScript();
        var registration = script.Descriptor.ScriptInvocations.Single();
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var token = CancellationToken.None;
        var request = ScriptControlsFixture.Save();
        var created = await fixture.Service.SaveAsync(request, token).ConfigureAwait(false);
        Assert.IsTrue(created.IsSuccess, created.Message);

        LocalAutomationDefinitionState? concurrent = null;
        async Task SaveConcurrentRevisionAsync()
        {
            var saved = await fixture.Service.SaveAsync(request with
            {
                TaskTarget = replacement,
                Name = "Other operator revision",
                ExpectedVersion = 1,
                IdempotencyKey = "concurrent-edit"
            }, token).ConfigureAwait(false);
            Assert.IsTrue(saved.IsSuccess, saved.Message);
            concurrent = saved.Value!.State.Definitions.Single();
        }

        var service = new Mock<ICameraAgentAutomationUiService>(MockBehavior.Strict);
        service.Setup(item => item.GetAsync(It.IsAny<CancellationToken>())).Returns(fixture.Service.GetAsync);
        service.Setup(item => item.SaveAsync(It.IsAny<LocalAutomationSaveRequest>(), It.IsAny<CancellationToken>()))
            .Returns(fixture.Service.SaveAsync);
        service.Setup(item => item.PreviewScheduleAsync(It.IsAny<LocalAutomationSaveRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (LocalAutomationSaveRequest preview, CancellationToken cancellation) =>
            {
                var result = await fixture.Service.PreviewScheduleAsync(preview, cancellation).ConfigureAwait(false);
                if (!atConfirmation && result.Kind == OperatorUiResultKind.Invalid)
                {
                    // Preview reads the expected version before checking the target. Interleave the other save
                    // after that read and before the component can refresh its registration choices.
                    await SaveConcurrentRevisionAsync().ConfigureAwait(false);
                }
                return result;
            });

        var context = AutomationScriptControlsTests.Context(service.Object);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();
        await page.WaitForElement("#automation-edit-script:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ChangeAsync(page, "name", "First operator edit").ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
        if (atConfirmation)
        {
            await ClickAsync(page, "save").ConfigureAwait(false);
            Assert.IsNotNull(page.Find("[aria-label='Next run preview']"));
        }

        script.Descriptor = script.Descriptor with { Targets = [replacement], ScriptInvocations = [registration with { Target = replacement }] };
        if (atConfirmation)
        {
            await SaveConcurrentRevisionAsync().ConfigureAwait(false);
            await ConfirmAsync(page).ConfigureAwait(false);
        }
        else
        {
            await ClickAsync(page, "save").ConfigureAwait(false);
        }

        Assert.IsNotNull(concurrent);
        Assert.AreEqual(2L, concurrent.Version);
        Assert.Contains("not a registered target", page.Find("dialog [role=alert]").TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll($"#automation-script-target option[value='{ScriptTarget}']"));
        await ChangeAsync(page, "script-target", replacement).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);

        Assert.Contains("This automation changed since the page was read", page.Find("dialog [role=alert]").TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(page.FindAll("#automation-confirm"));
        var current = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(concurrent.Version, current.Version);
        Assert.AreEqual(concurrent.RevisionSha256, current.RevisionSha256);
        Assert.AreEqual(concurrent.Definition, current.Definition);
    }

    [TestMethod]
    public async Task HistoryKeepsSourceRetryBoundToTheRecordedWindowWhenTheLiveTaskIsAnUnavailableScript()
    {
        var script = RegisteredScript();
        using var registry = MixedRegistry(script);
        using var fixture = new AutomationWizardFixture(registry: registry.Registry);
        var token = CancellationToken.None;
        var source = AutomationWizardFixture.Request() with { TaskTarget = "test-rig" };
        var saved = await fixture.Service.SaveAsync(source, token).ConfigureAwait(false);
        var retained = saved.Value!.State.Definitions.Single().NextOccurrence!;
        fixture.Clock.Advance(retained.ScheduledForUtc - fixture.Clock.GetUtcNow());
        Assert.IsTrue(await fixture.Store.TryBeginOccurrenceAsync(retained, token).ConfigureAwait(false));
        await fixture.Store.CompleteRunAsync(retained.RunKey, LocalAutomationRunOutcome.Failed, "Fixture image failure", token).ConfigureAwait(false);

        var replacement = await fixture.Service.SaveAsync(ScriptControlsFixture.Save(id: source.DefinitionId) with
        {
            ExpectedVersion = 1,
            Name = "Replacement script"
        }, token).ConfigureAwait(false);
        Assert.IsTrue(replacement.IsSuccess, replacement.Message);
        var entry = (await fixture.Store.GetRunnerViewAsync(token).ConfigureAwait(false)).Single();
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsTrue(await fixture.Store.TryBeginRunAsync(entry, "script-failed", fixture.Clock.GetUtcNow(), null, token).ConfigureAwait(false));
        await fixture.Store.CompleteRunAsync("script-failed", LocalAutomationRunOutcome.Failed,
            "script.timeout; exit=137; stdoutBytes=0; stderrBytes=0", token).ConfigureAwait(false);
        script.Descriptor = script.Descriptor with { Available = false, Targets = [], ScriptInvocations = [] };

        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();
        page.WaitForElement("#automation-refresh:not([disabled])");
        await page.FindAll(".automation-tabs button")[2].ClickAsync(new()).ConfigureAwait(false);
        var history = page.FindAll("#automation-runs tbody tr");
        var scriptRow = history.Single(row => row.QuerySelector("td:nth-child(2) strong")!.TextContent == "Replacement script");
        Assert.Contains(ScriptTarget, scriptRow.TextContent, StringComparison.Ordinal);
        Assert.Contains("exit=137; stdoutBytes=0; stderrBytes=0", scriptRow.TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(scriptRow.QuerySelectorAll(".automation-run-control, [data-script-action=stop]"));
        Assert.IsFalse(scriptRow.TextContent.Contains("Source window and provenance", StringComparison.Ordinal));
        Assert.AreEqual("Retry", page.Find(".automation-run-control summary").TextContent);
        Assert.AreEqual("Retry for " + retained.Definition.Name, page.Find(".automation-run-control legend").TextContent);
        await page.Find(".automation-run-control input[maxlength]").InputAsync(new() { Value = "Retry retained window" }).ConfigureAwait(false);
        await page.WaitForElement(".automation-run-control button:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        page.WaitForAssertion(() => Assert.IsEmpty(page.FindAll(".automation-run-control")));
        page.WaitForElement("#automation-refresh:not([disabled])");

        var result = await fixture.Store.GetStateAsync(token).ConfigureAwait(false);
        var retry = result.ActiveRuns.Single();
        Assert.AreEqual(2, retry.Attempt);
        Assert.AreEqual(retained, retry.Occurrence);
        Assert.IsEmpty(result.RetryableSourceWindowRunKeys);
    }

    [TestMethod]
    public async Task RunNowQueuesDuringAScheduledRunAndStoppingThatExactRetainedRevisionLeavesTheQueueIntact()
    {
        using var fixture = new ScriptControlsFixture();
        var token = CancellationToken.None;
        var entered = ScriptControlsFixture.Signal();
        fixture.Stub.Execute = async (_, cancellation) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw new LocalAutomationDrainedCancellationException(new(LocalAutomationRunOutcome.Interrupted,
                    "script.cancelled; exit=137; stdoutBytes=0; stderrBytes=0"), fixture.Clock.GetUtcNow(), cancellation);
            }
            throw new InvalidOperationException("The running fixture must be cancelled.");
        };
        await fixture.Store.InitializeAsync(token).ConfigureAwait(false);
        await fixture.Service.SaveAsync(ScriptControlsFixture.Save(), token).ConfigureAwait(false);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.Runner.SweepAsync(token).ConfigureAwait(false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        var running = (await fixture.Store.GetStateAsync(token).ConfigureAwait(false)).ActiveRuns.Single();

        fixture.Stub.Target = "registered.replacement";
        var edited = await fixture.Service.SaveAsync(ScriptControlsFixture.Save(fixture.Stub.Target) with
        {
            Name = "Revised check",
            ExpectedVersion = 1,
            IdempotencyKey = "revise"
        }, token).ConfigureAwait(false);
        Assert.IsTrue(edited.IsSuccess, edited.Message);
        var nextScheduled = edited.Value!.State.Definitions.Single().NextRunUtc;

        var context = AutomationScriptControlsTests.Context(fixture.Service);
        await using var contextLifetime = context.ConfigureAwait(false);
        var page = context.Render<AutomationsPage>();
        await page.WaitForElement("[data-script-action=run-now]:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ConfirmAsync(page, "[data-script-action=confirm]").ConfigureAwait(false);
        Assert.IsTrue(page.Find("[data-script-action=run-now]").HasAttribute("disabled"));
        var afterQueue = await fixture.Store.GetStateAsync(token).ConfigureAwait(false);
        Assert.AreEqual(nextScheduled, afterQueue.Definitions.Single().NextRunUtc);
        var queued = afterQueue.ActiveRuns.Single(run => run.Outcome == LocalAutomationRunOutcome.Queued);
        Assert.AreEqual(2L, queued.Occurrence!.DefinitionVersion);

        await page.FindAll(".automation-tabs button")[2].ClickAsync(new()).ConfigureAwait(false);
        var history = page.FindAll("#automation-runs tbody tr");
        var scheduledRow = history.Single(row => row.QuerySelector("td:nth-child(3)")!.TextContent == "Periodic");
        var manualRow = history.Single(row => row.QuerySelector("td:nth-child(3)")!.TextContent == "Run now");
        Assert.Contains(running.RunKey, scheduledRow.TextContent, StringComparison.Ordinal);
        Assert.Contains(ScriptTarget, scheduledRow.TextContent, StringComparison.Ordinal);
        Assert.Contains(fixture.Stub.Target, manualRow.TextContent, StringComparison.Ordinal);
        var revision = scheduledRow.QuerySelectorAll(".automation-run-provenance dt")
            .Single(label => label.TextContent == "Definition revision");
        Assert.AreEqual($"{running.Occurrence!.DefinitionVersion} / {running.RevisionSha256}", revision.NextElementSibling!.TextContent);
        await scheduledRow.QuerySelector("[data-script-action=stop]")!.ClickAsync(new()).ConfigureAwait(false);
        Assert.Contains("wait for its process tree", page.Find("[aria-label='Confirm script command']").TextContent, StringComparison.Ordinal);
        await ConfirmAsync(page, "[data-script-action=confirm]").ConfigureAwait(false);

        var final = await fixture.Store.GetStateAsync(token).ConfigureAwait(false);
        var stopped = final.Runs.Single(run => run.RunKey == running.RunKey);
        Assert.AreEqual(LocalAutomationRunOutcome.Interrupted, stopped.Outcome);
        Assert.AreEqual(running.Occurrence, stopped.Occurrence);
        Assert.AreEqual(queued, final.ActiveRuns.Single());
        Assert.AreEqual(nextScheduled, final.Definitions.Single().NextRunUtc);
        Assert.IsTrue(final.Definitions.Single().Definition.Enabled);
    }

    private static FakePeriodicTaskAdapter RegisteredScript() => new(LocalAutomationTaskKind.CustomScript)
    {
        MinimumIntervalSeconds = 60,
        Descriptor = new(LocalAutomationTaskKind.CustomScript, "Registered script", [LocalAutomationTriggerKind.Periodic],
            [ScriptTarget], true, null)
        {
            ScriptInvocations = [new(ScriptTarget, "registered", 30, 1048576, 65536, 2)]
        }
    };

    private static PeriodicRegistryHarness MixedRegistry(ILocalAutomationPeriodicTaskAdapter script)
        => new(TimeProvider.System, [script], [new FakeWindowTaskAdapter(), new FakeWindowTaskAdapter(LocalAutomationTaskKind.TimeLapseGeneration)]);

    private static async Task OpenEditorAsync(IRenderedComponent<AutomationsPage> page, string id, string name)
    {
        await page.WaitForElement("#automation-create:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        await ChangeAsync(page, "id", id).ConfigureAwait(false);
        await ChangeAsync(page, "name", name).ConfigureAwait(false);
    }

    private static async Task StartScriptStepAsync(IRenderedComponent<AutomationsPage> page)
    {
        await ChangeAsync(page, "task", nameof(LocalAutomationTaskKind.CustomScript)).ConfigureAwait(false);
        await ClickAsync(page, "save").ConfigureAwait(false);
    }

    private static Task ChangeAsync(IRenderedComponent<AutomationsPage> page, string field, string value)
        => page.Find($"#automation-{field}").ChangeAsync(new() { Value = value });

    private static Task ClickAsync(IRenderedComponent<AutomationsPage> page, string action)
        => page.Find($"#automation-{action}").ClickAsync(new());

    private static async Task ConfirmAsync(IRenderedComponent<AutomationsPage> page, string selector = "#automation-confirm")
    {
        await page.WaitForElement($"{selector}:not([disabled])").ClickAsync(new()).ConfigureAwait(false);
        page.WaitForAssertion(() => Assert.IsEmpty(page.FindAll(selector)));
        page.WaitForElement("#automation-refresh:not([disabled])");
    }
}
