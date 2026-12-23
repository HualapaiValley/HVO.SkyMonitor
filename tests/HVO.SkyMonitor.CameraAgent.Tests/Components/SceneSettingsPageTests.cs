using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using static HVO.SkyMonitor.CameraAgent.Settings.CameraAgentSettingsCatalogue;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class SceneSettingsPageTests
{
    private const string ModulePath = "./Components/Operations/SceneSettingsEditor.razor.js";
    private const string ConstellationInput = "#scene-constellation-ids";
    private static readonly string[] CustomConstellationIds = ["ORI"];

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearingAndEditingALoadedCustomSetKeepsItsInputMounted(bool canMutate)
    {
        var context = OperatorUiTestData.CreateContext(canMutate);
        await using var lifetime = context.ConfigureAwait(false);
        var module = context.JSInterop.SetupModule(ModulePath);
        module.Setup<CameraAgentSettingsGroupState>("load").SetResult(await LoadSavedDeepProfileAsync().ConfigureAwait(false));
        module.Setup<SceneContentPreview>("preview", _ => true).SetException(new JSException("Catalog unavailable"));
        var cut = context.Render<SceneSettingsPage>();
        if (!canMutate)
        {
            Assert.AreEqual("Running values", cut.WaitForElement("#scene-running-heading").TextContent);
            Assert.Contains("Pipeline constellation IDs", cut.Find(".scene-readout").TextContent);
            Assert.IsEmpty(cut.FindAll("input, select, #scene-save"));
            return;
        }

        Assert.AreEqual("ORI", cut.WaitForElement(ConstellationInput).GetAttribute("value"));
        Assert.HasCount(1, cut.FindAll("#scene-save"));

        await cut.Find(ConstellationInput).InputAsync("").ConfigureAwait(false);
        Assert.AreEqual("Custom", cut.Find("#scene-constellation-preset").GetAttribute("value"));
        Assert.AreEqual("", cut.Find(ConstellationInput).GetAttribute("value"));

        await cut.Find(ConstellationInput).InputAsync("CY").ConfigureAwait(false);
        Assert.AreEqual("CY", cut.Find(ConstellationInput).GetAttribute("value"));
        Assert.IsTrue(cut.Find("#scene-save").HasAttribute("disabled"));
        await cut.Find(ConstellationInput).InputAsync("CYG").ConfigureAwait(false);
        Assert.AreEqual("CYG", cut.Find(ConstellationInput).GetAttribute("value"));
        Assert.IsFalse(cut.Find("#scene-save").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task DeepRemainsSelectedDuringFailedPreviewAndIncompleteConstellationEdit()
    {
        var context = OperatorUiTestData.CreateContext();
        await using var lifetime = context.ConfigureAwait(false);
        var module = context.JSInterop.SetupModule(ModulePath);
        module.Setup<CameraAgentSettingsGroupState>("load").SetResult(await LoadSavedDeepProfileAsync().ConfigureAwait(false));
        var pending = module.Setup<SceneContentPreview>("preview", _ => true);
        var cut = context.Render<SceneSettingsPage>();
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(1, pending.Invocations);
            Assert.AreEqual("Deep", cut.Find("#scene-depth-preset").GetAttribute("value"));
        });
        await cut.Find("details summary").ClickAsync(new()).ConfigureAwait(false);
        Assert.IsTrue(cut.Find("details").HasAttribute("open"));

        var renders = cut.RenderCount;
        pending.SetException(new JSException("Catalog unavailable"));
        cut.WaitForAssertion(() => Assert.IsGreaterThan(renders, cut.RenderCount));
        Assert.AreEqual("Deep", cut.Find("#scene-depth-preset").GetAttribute("value"));
        Assert.IsTrue(cut.Find("details").HasAttribute("open"));

        await cut.Find("details summary").ClickAsync(new()).ConfigureAwait(false);
        await cut.Find(ConstellationInput).InputAsync("C").ConfigureAwait(false);
        Assert.AreEqual("Deep", cut.Find("#scene-depth-preset").GetAttribute("value"));
        Assert.IsFalse(cut.Find("details").HasAttribute("open"));
        Assert.HasCount(1, pending.Invocations);
    }

    [TestMethod]
    public async Task DisposalCancelsPendingPreview()
    {
        var context = OperatorUiTestData.CreateContext();
        await using var lifetime = context.ConfigureAwait(false);
        var module = context.JSInterop.SetupModule(ModulePath);
        module.Setup<CameraAgentSettingsGroupState>("load").SetResult(await LoadSavedDeepProfileAsync().ConfigureAwait(false));
        var pending = module.Setup<SceneContentPreview>("preview", _ => true);
        var cut = context.Render<SceneSettingsPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, pending.Invocations));
        var token = pending.Invocations.Single().CancellationToken!.Value;
        Assert.IsTrue(token.CanBeCanceled);

        await context.DisposeComponentsAsync().ConfigureAwait(false);

        Assert.IsTrue(token.IsCancellationRequested);
        pending.SetException(new OperationCanceledException(token));
    }

    [TestMethod]
    public async Task DisposalReleasesModuleWhenImportCompletesLate()
    {
        var context = OperatorUiTestData.CreateContext();
        await using var lifetime = context.ConfigureAwait(false);
        var imported = new TaskCompletionSource<IJSObjectReference>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new Mock<IJSObjectReference>(MockBehavior.Strict);
        module.Setup(reference => reference.DisposeAsync()).Returns(() =>
        {
            released.SetResult();
            return ValueTask.FromException(new JSDisconnectedException("Circuit closed"));
        });
        var token = CancellationToken.None;
        var javascript = new Mock<IJSRuntime>(MockBehavior.Strict);
        javascript.Setup(runtime => runtime.InvokeAsync<IJSObjectReference>("import", It.IsAny<CancellationToken>(),
                It.Is<object?[]?>(args => args != null && args.Length == 1 && Equals(args[0], ModulePath))))
            .Returns((string _, CancellationToken cancellationToken, object?[]? _) =>
            {
                token = cancellationToken;
                return new ValueTask<IJSObjectReference>(imported.Task);
            });
        context.Services.AddSingleton(javascript.Object);
        var cut = context.Render<SceneSettingsPage>();
        cut.WaitForAssertion(() => Assert.IsTrue(token.CanBeCanceled));

        await context.DisposeComponentsAsync().ConfigureAwait(false);
        Assert.IsTrue(token.IsCancellationRequested);
        imported.SetResult(module.Object);
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        module.Verify(reference => reference.DisposeAsync(), Times.Once);
        module.VerifyNoOtherCalls();
    }

    private static async Task<CameraAgentSettingsGroupState> LoadSavedDeepProfileAsync()
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        var current = await host.GroupAsync(SceneContentGroup).ConfigureAwait(false);
        var saved = await host.WriteAsync(SceneContentGroup, current.Version, new Dictionary<string, object?>
        {
            [DepthPresetKey] = "Deep",
            [ConstellationIdsKey] = CustomConstellationIds
        }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome);
        return saved.Group!;
    }
}
