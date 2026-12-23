using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CaptureScalarOptionsEditorTests
{
    [TestMethod]
    [DataRow("cLoUdPresentationLayer", "cloud-layer", "Cloud layer", "lineThickness", "4")]
    public void RetainedLayerPanelPreservesSourceAndDisabledGraphWithAccessibleControls(string alias, string section, string title, string field, string value)
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{ "WidthPixels":1936, "HeightPixels":1216, "Value":null, "EnvironmentalKinds":[], "StackPreviewVariant":"retained-stack", "OutputVariant":"retained-output", "FactsOutputVariant":"retained-facts", "MaskOutputVariant":"retained-mask", "LabelOutputVariant":"retained-label", "future":[1e+02], "Future":null }""";
        var service = Configure(context, alias, source);
        var step = service.RevisionDetail!.Pipeline.Steps[0];
        service.RevisionDetail = service.RevisionDetail with { Pipeline = service.RevisionDetail.Pipeline with { Steps = [step with { Enabled = false, DependsOn = ["$raw"] }] } };
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=" + section + "#" + section);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        var panel = cut.Find("#" + section + "[aria-label='" + title + "']");
        Assert.HasCount(section == "cloud-layer" ? 2 : 4, panel.QuerySelectorAll("input"));
        foreach (var input in panel.QuerySelectorAll("input"))
        {
            Assert.IsNotEmpty(cut.Find("label[for='" + input.Id + "']").TextContent);
            foreach (var id in input.GetAttribute("aria-describedby")!.Split(' ')) Assert.IsNotNull(cut.Find("#" + id));
        }
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        var inputField = cut.Find("#node-options-0-" + field);
        var original = inputField.GetAttribute("value")!;
        inputField.Change(value);
        inputField.Change(original);
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        inputField.Change(value);
        if (section == "cloud-layer") cut.Find("#node-options-0-drawLabels").Change(false);
        else
        {
            cut.Find("#node-options-0-scale").Change("2");
            cut.Find("#node-options-0-lineSpacing").Change("8");
        }
        var path = Path.Combine(TestContext.TestResultsDirectory!, section + "-options.html");
        File.WriteAllText(path, "<!doctype html><html lang='en' data-theme='hvo-dark'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Retained layer options</title><body data-theme='hvo-dark'>" + cut.Markup + "</body></html>");
        TestContext.AddResultFile(path);
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline.Steps[0];
        Assert.IsFalse(saved.Enabled);
        string[] expectedDependencies = ["$raw"];
        CollectionAssert.AreEqual(expectedDependencies, saved.DependsOn!.ToArray());
        Assert.AreEqual(source[..^2] + (section == "cloud-layer" ? ",\"drawLabels\":false,\"lineThickness\":4 }" : ",\"scale\":2,\"inset\":16,\"lineSpacing\":8 }"), saved.Options!.Value.GetRawText());
        Assert.AreEqual(source, service.RevisionDetail.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    [DataRow("CloudPresentationLayer", "lineThickness", "0")]
    [DataRow("CloudPresentationLayer", "lineThickness", "9")]
    public void RetainedLayerInvalidEditInvalidatesPreview(string alias, string field, string value)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, alias, null);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-" + field).Change("3");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-" + field).Change(value);
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsNotEmpty(cut.FindAll(".option-errors[role='alert'] li"));
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    [DataRow("cloud-layer", "CloudPresentationLayerV6")]
    public void RetainedLayerMissingAndUnsupportedNodesStayUnchanged(string section, string unsupported)
    {
        foreach (var alias in new[] { "Telemetry", unsupported })
        {
            using var context = OperatorUiTestData.CreateContext();
            var service = Configure(context, alias, "{\"future\":null}");
            context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=" + section + "#" + section);
            var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
            StringAssert.Contains(cut.Find(".validation-details").TextContent, "no supported", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll("#" + section + ", .conversion-review"));
            Assert.IsEmpty(service.Created);
        }
    }
}
