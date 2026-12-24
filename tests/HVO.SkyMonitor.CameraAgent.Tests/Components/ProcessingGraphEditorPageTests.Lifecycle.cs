using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class ProcessingGraphEditorPageTests
{
    private const string BuilderRoute = "/operations/pipeline/graphs/new";
    private static readonly string[] PreviewInteropCalls = ["zoom", "focusInspector", "drawOverlay", "download"];

    [TestMethod]
    public void SavedDraftCanRetryValidationAndOffersActivationOnlyAfterSuccess()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var state = service.Registry!.Revisions[0] with { RevisionId = "draft-created", Lifecycle = ProcessingGraphRevisionLifecycle.Validated };
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#builder-save").Click();
        Assert.AreEqual("Draft", cut.Find(".builder-toolbar .builder-state").TextContent);
        Assert.IsEmpty(cut.FindAll(".builder-toolbar .builder-action"));

        service.RevisionMutation = _ => OperatorUiResult<ProcessingGraphRevisionState>.Failure(OperatorUiResultKind.Unavailable, "Validation unavailable.");
        cut.Find("#builder-validate").Click();
        StringAssert.Contains(cut.Find(".validation-bar [role='alert']").TextContent, "Validation unavailable.", StringComparison.Ordinal);
        Assert.AreEqual("Draft", cut.Find(".builder-toolbar .builder-state").TextContent);
        Assert.IsEmpty(cut.FindAll(".builder-toolbar .builder-action"));
        Assert.IsFalse(cut.Find("#builder-validate").HasAttribute("disabled"));

        service.RevisionMutation = _ => OperatorUiResult<ProcessingGraphRevisionState>.Success(state);
        cut.Find("#builder-validate").Click();
        Assert.AreEqual("Validated", cut.Find(".builder-toolbar .builder-state").TextContent);
        var activate = cut.Find(".builder-toolbar .builder-action");
        Assert.AreEqual("Activate…", activate.TextContent);
        Assert.AreEqual("/operations/pipeline/graphs", activate.GetAttribute("href"));
        Assert.HasCount(2, service.Commands);
        Assert.IsTrue(service.Commands.All(command => command.Action == "validate" && command.RevisionId == state.RevisionId));
    }

    [TestMethod]
    public void PreviewFailureBlocksSaveAndUnavailableSaveKeepsRetryKey()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var preview = service.Preview;
        var create = service.Create;
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        service.Preview = _ => OperatorUiResult<CaptureProcessingPlanPreview>.Failure(OperatorUiResultKind.Invalid, "Incompatible producer.");
        cut.Find("#builder-save").Click();
        StringAssert.Contains(cut.Find(".validation-bar [role='alert']").TextContent, "Incompatible producer.", StringComparison.Ordinal);
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);

        service.Preview = preview;
        cut.Find("#builder-validate").Click();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        service.Create = _ => OperatorUiResult<ProcessingGraphRevisionState>.Failure(OperatorUiResultKind.Unavailable, "Save unavailable.");
        cut.Find("#builder-save").Click();
        StringAssert.Contains(cut.Find(".validation-bar [role='alert']").TextContent, "Save unavailable.", StringComparison.Ordinal);

        service.Create = create;
        cut.Find("#builder-save").Click();
        Assert.AreEqual("Draft", cut.Find(".builder-toolbar .builder-state").TextContent);
        Assert.HasCount(2, service.Created);
        Assert.AreEqual(service.Created[0].Key, service.Created[1].Key);
    }

    [TestMethod]
    public void LeavingSectionDeepLinkReloadsInstallerDefaultsOnTheSamePage()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, new([new("CloudAssessment", "active-cloud", DependsOn: ["$raw"])]));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(BuilderRoute + "?section=cloud-assessment");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.IsNotNull(cut.Find(".canvas-node.selected[data-node-id='active-cloud']"));
        Assert.AreEqual("night", cut.Find(".builder-toolbar input").GetAttribute("value"));

        navigation.NavigateTo(BuilderRoute);

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("installer-defaults", cut.Find(".builder-toolbar input").GetAttribute("value"));
            Assert.IsEmpty(cut.FindAll(".builder-inspector, [data-node-id='active-cloud']"));
            Assert.IsNotNull(cut.Find("[data-node-id='CloudAssessment']"));
        });
        navigation.NavigateTo(BuilderRoute + "?section=cloud-assessment");
        Assert.IsNotNull(cut.WaitForElement(".canvas-node.selected[data-node-id='active-cloud']"));
    }

    [TestMethod]
    [DataRow("preview")]
    [DataRow("save")]
    [DataRow("validate")]
    public async Task StaleOperationsCannotChangeRevisionOrClearItsBusyState(string operation)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, new([new("CloudAssessment", DependsOn: ["$raw"])]));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        var preview = service.Preview!;
        var saved = service.Registry!.Revisions[0] with { RevisionId = "stale-result", Lifecycle = ProcessingGraphRevisionLifecycle.Validated };
        var oldPreview = new TaskCompletionSource<OperatorUiResult<CaptureProcessingPlanPreview>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldWrite = new TaskCompletionSource<OperatorUiResult<ProcessingGraphRevisionState>>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (operation is "save" or "validate")
            await cut.Find("button[data-module='PredictedSmallBodyLayer']").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        if (operation == "validate")
        {
            await cut.Find("#builder-save").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
            Assert.AreEqual("Draft", cut.Find(".builder-toolbar .builder-state").TextContent);
            service.PendingValidation = oldWrite.Task;
        }
        else if (operation == "save")
        {
            service.PendingCreate = oldWrite.Task;
        }
        else
        {
            service.PendingPreview = oldPreview.Task;
        }

        var oldClick = cut.Find(operation == "save" ? "#builder-save" : "#builder-validate").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find("#builder-validate").HasAttribute("disabled")));
        if (operation == "validate")
        {
            await cut.Find("#builder-validate").ClickAsync(new MouseEventArgs()).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.HasCount(1, service.Commands);
        }

        var detail = service.RevisionDetail!;
        service.RevisionDetail = detail with { State = detail.State with { RevisionId = "rev-next", Name = "next revision" } };
        service.RevisionDetailHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>.Success(service.RevisionDetail));
        navigation.NavigateTo(BuilderRoute + "?from=rev-next");
        cut.WaitForAssertion(() => Assert.AreEqual("next revision", cut.Find(".builder-toolbar input").GetAttribute("value")));
        Assert.IsFalse(cut.Find("#builder-validate").HasAttribute("disabled"));
        var currentPreview = new TaskCompletionSource<OperatorUiResult<CaptureProcessingPlanPreview>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PendingPreview = currentPreview.Task;
        var currentClick = cut.Find("#builder-validate").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find("#builder-validate").HasAttribute("disabled")));

        oldPreview.SetResult(OperatorUiResult<CaptureProcessingPlanPreview>.Failure(OperatorUiResultKind.Invalid, "Stale error."));
        oldWrite.SetResult(OperatorUiResult<ProcessingGraphRevisionState>.Success(saved));
        await oldClick.ConfigureAwait(false);
        Assert.IsTrue(cut.Find("#builder-validate").HasAttribute("disabled"));
        Assert.IsEmpty(cut.FindAll(".builder-toolbar .builder-action, .validation-bar a"));
        Assert.IsFalse(cut.Markup.Contains("Stale error.", StringComparison.Ordinal));

        currentPreview.SetResult(preview(detail.Pipeline));
        await currentClick.ConfigureAwait(false);
        Assert.IsFalse(cut.Find("#builder-validate").HasAttribute("disabled"));
        Assert.AreEqual("Editing revision", cut.Find(".builder-toolbar .builder-state").TextContent);
    }

    [TestMethod]
    public async Task LateRevisionReadCannotReplaceNewerRoute()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, new([new("CloudAssessment", "old-cloud", DependsOn: ["$raw"])]));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var stale = new TaskCompletionSource<OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RevisionDetailHandler = (_, _) => new(stale.Task);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.IsTrue(cut.Markup.Contains("Loading pipeline builder", StringComparison.Ordinal));

        navigation.NavigateTo(BuilderRoute);
        Assert.IsNotNull(cut.WaitForElement("[data-node-id='CloudAssessment']"));
        var nextRender = cut.RenderCount;
        stale.SetResult(OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>.Success(service.RevisionDetail!));
        await cut.WaitForAssertionAsync(() => Assert.IsGreaterThan(nextRender, cut.RenderCount)).ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll("[data-node-id='old-cloud']"));
        Assert.AreEqual("installer-defaults", cut.Find(".builder-toolbar input").GetAttribute("value"));
    }

    [TestMethod]
    public async Task PendingJavaScriptModuleImportIsSharedAndDisposedWhenItResolvesLate()
    {
        using var context = OperatorUiTestData.CreateContext();
        var runtime = new BuilderJsRuntime();
        context.Services.AddSingleton<IJSRuntime>(runtime);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        var zoom = cut.Find("button[aria-label='Zoom in']").ClickAsync(new MouseEventArgs());
        var export = cut.FindAll(".builder-toolbar button").Single(button => button.TextContent == "Export").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => Assert.AreEqual(1, runtime.ImportCalls)).ConfigureAwait(false);

        var disposal = cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        await cut.InvokeAsync(() => Assert.IsTrue(runtime.ImportToken.IsCancellationRequested)).ConfigureAwait(false);
        runtime.Import.SetResult(runtime.Module);

        await Task.WhenAll(zoom, export, disposal).ConfigureAwait(false);
        Assert.AreEqual(1, runtime.Module.Disposals);
        Assert.IsEmpty(runtime.Module.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ZoomAndExportTolerateDisconnectedOrDisposedModule(bool disconnected)
    {
        using var context = OperatorUiTestData.CreateContext();
        var runtime = new BuilderJsRuntime();
        runtime.Import.SetResult(runtime.Module);
        runtime.Module.Failure = disconnected ? new JSDisconnectedException("Circuit closed.") : new ObjectDisposedException("module");
        context.Services.AddSingleton<IJSRuntime>(runtime);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context), "ScenePresentation");

        await cut.Find("button[aria-label='Zoom out']").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        await cut.FindAll(".builder-toolbar button").Single(button => button.TextContent == "Export").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);

        Assert.AreEqual(1, runtime.ImportCalls);
        CollectionAssert.AreEquivalent(PreviewInteropCalls, runtime.Module.Calls.Select(call => call.Identifier).Distinct().ToArray());
        Assert.AreEqual(2, runtime.Module.Calls.Count(call => call.Identifier == "zoom"));
        Assert.AreEqual(1, runtime.Module.Calls.Count(call => call.Identifier == "download"));
        Assert.IsTrue(runtime.Module.Calls.All(call => call.Token == runtime.ImportToken && call.Token.CanBeCanceled));
    }

    [TestMethod]
    public async Task BusyStateDisablesDropCellsAndIgnoresDrop()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var pending = new TaskCompletionSource<OperatorUiResult<CaptureProcessingPlanPreview>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PendingPreview = pending.Task;
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        await cut.Find("button[data-module='PredictedSmallBodyLayer']").DragStartAsync(new DragEventArgs()).ConfigureAwait(false);

        var validateTask = cut.Find("#builder-validate").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find("#builder-validate").HasAttribute("disabled")));
        Assert.IsTrue(cut.FindAll(".drop-cell").All(static button => button.HasAttribute("disabled")));

        await cut.Find(".canvas-band[data-slot='Presentation']").DropAsync(new DragEventArgs()).ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".canvas-node[data-node-id='PredictedSmallBodyLayer']"));

        pending.SetResult(service.Preview!(CapturePipelineConfig.Empty));
        await validateTask.ConfigureAwait(false);
        Assert.IsTrue(cut.FindAll(".drop-cell").All(static button => !button.HasAttribute("disabled")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task JsExceptionIsCaughtAndLoggedAndFaultedModuleTaskIsToleratedOnDispose(bool faultImport)
    {
        using var context = OperatorUiTestData.CreateContext();
        var runtime = new BuilderJsRuntime();
        var logger = new RecordingLogger();
        if (faultImport)
        {
            runtime.Import.SetException(new JSException("Module import failed."));
        }
        else
        {
            runtime.Import.SetResult(runtime.Module);
            runtime.Module.Failure = new JSException("Canvas draw failed.");
        }
        context.Services.AddSingleton<IJSRuntime>(runtime);
        context.Services.AddSingleton<ILogger<ProcessingGraphEditorPage>>(logger);

        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context), "ScenePresentation");
        await cut.Find("button[aria-label='Zoom out']").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).ConfigureAwait(false);

        Assert.IsNotEmpty(logger.Warnings);
        Assert.IsTrue(logger.Warnings.Any(message => message.Contains("zoom", StringComparison.Ordinal)));
        Assert.AreEqual(faultImport ? 0 : 1, runtime.Module.Disposals);
    }

    private sealed class RecordingLogger : ILogger<ProcessingGraphEditorPage>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class BuilderJsRuntime : IJSRuntime
    {
        public TaskCompletionSource<IJSObjectReference> Import { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BuilderJsModule Module { get; } = new();
        public int ImportCalls { get; private set; }
        public CancellationToken ImportToken { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "import")
                return default!;
            if (args is [string path] && path.EndsWith("SceneSettingsEditor.razor.js", StringComparison.Ordinal))
                return (TValue)(object)new BuilderJsModule();
            ImportCalls++;
            ImportToken = cancellationToken;
            return (TValue)(object)await Import.Task.ConfigureAwait(false);
        }
    }

    private sealed class BuilderJsModule : IJSObjectReference
    {
        public List<(string Identifier, CancellationToken Token)> Calls { get; } = [];
        public Exception? Failure { get; set; }
        public int Disposals { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, cancellationToken));
            return Failure is { } failure ? ValueTask.FromException<TValue>(failure) : ValueTask.FromResult<TValue>(default!);
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }
}
