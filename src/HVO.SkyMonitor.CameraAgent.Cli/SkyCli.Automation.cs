using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Cli.Client;

namespace HVO.SkyMonitor.CameraAgent.Cli;

internal static partial class SkyCli
{
    private const string AutomationsRoute = SkyApiClient.OperationsRoute + "automations";

    internal sealed partial class CommandBuilder
    {
        private Command CreateAutomationCommand() => new("automation", "Manage CameraAgent schedules and inspect product sources and usage.")
        {
            CreateAutomationReadCommand("list", "List definitions, upcoming runs and history.", "", null),
            CreateAutomationReadCommand("catalog", "Show available task types, including the current producer targets.", "", "registry"),
            CreateAutomationReadCommand("products", "Show eligible still sources and meteor-lane drain status.", "/products", null),
            CreateAutomationReadCommand("usage", "Show read-only processing graph usage and Automations links.", "/usage", null),
            CreateAutomationShowCommand(),
            CreateAutomationDocumentCommand("save", "Create or edit a versioned definition.", "/definitions", changes: true),
            CreateAutomationDocumentCommand("preview", "Review a definition and its next scheduled window.", "/preview", changes: false),
            CreateAutomationDocumentCommand("source-windows", "List accepted periods and selection policies for a draft.", "/source-windows", changes: false),
            CreateAutomationDefinitionChange("enable", "Enable a definition using its current preset."),
            CreateAutomationDefinitionChange("disable", "Disable a scheduled definition."),
            CreateAutomationDefinitionChange("rebind", "Bind a definition to the active replacement preset of the same product."),
            CreateAutomationOccurrenceCommand("remove", "Remove a definition and keep its retained history.", "removal"),
            CreateAutomationOccurrenceCommand("backfill", "Backfill a settled source window.", "backfill"),
            CreateAutomationOccurrenceCommand("retry", "Retry a retained source-window attempt.", "retry"),
            CreateAutomationOccurrenceCommand("script-run-now", "Queue a registered script invocation.", "script-run-now"),
            CreateAutomationOccurrenceCommand("script-stop", "Stop or withdraw a specific active script run.", "script-stop"),
            CreateAutomationPreviewBackfillCommand(),
            CreateAutomationCaptureCommand(pause: true),
            CreateAutomationCaptureCommand(pause: false),
            CreateAutomationBindSourceCommand()
        };

        private Command CreateAutomationReadCommand(string name, string description, string suffix, string? field)
        {
            var command = new Command(name, description);
            SetAction(command, async (context, _, token) =>
            {
                using var client = context.Connect();
                var state = await client.GetAsync(AutomationsRoute + suffix, token).ConfigureAwait(false);
                if (!context.Json && name == "list")
                {
                    var entries = state.GetProperty("definitions").EnumerateArray().ToArray();
                    SkyCliFormat.WriteTable(context.Out, ["ID", "NAME", "VERSION", "STATE", "NEXT RUN"], entries.Select(static entry =>
                    {
                        var definition = entry.GetProperty("definition");
                        return (IReadOnlyList<string>)[SkyJson.Text(definition, "definitionId") ?? "—", SkyJson.Text(definition, "name") ?? "—",
                            entry.GetProperty("version").ToString(), entry.TryGetProperty("registryRejection", out var rejection) &&
                                rejection.ValueKind == JsonValueKind.Object ? "Unavailable" : definition.GetProperty("enabled").GetBoolean() ? "Enabled" : "Disabled",
                            SkyJson.Text(entry, "nextRunUtc") ?? "—"];
                    }));
                }
                else
                    context.WriteJson(field is null ? state : state.GetProperty(field));
                return 0;
            });
            return command;
        }

        private Command CreateAutomationShowCommand()
        {
            var id = AutomationId();
            var command = new Command("show", "Read one definition, its version and its recorded history.") { id };
            SetAction(command, async (context, args, token) =>
            {
                using var client = context.Connect();
                var state = await client.GetAsync(AutomationsRoute, token).ConfigureAwait(false);
                context.WriteJson(FindAutomation(state, args.GetRequiredValue(id)));
                return 0;
            });
            return command;
        }

        private Command CreateAutomationDocumentCommand(string name, string description, string suffix, bool changes)
        {
            var file = new Argument<string>("file") { Description = "Definition JSON file, or '-' for standard input." };
            RejectOption(file, allowDash: true);
            var command = new Command(name, description) { file };
            SetAction(command, async (context, args, token) =>
            {
                var draft = await ReadAutomationDocumentAsync(context, args.GetRequiredValue(file), token).ConfigureAwait(false);
                using var client = context.Connect();
                var route = AutomationsRoute + suffix;
                var result = changes
                    ? await context.SendChangeAsync(client, HttpMethod.Post, route, draft, "the automation definition", token).ConfigureAwait(false)
                    : await client.SendAsync(HttpMethod.Post, route, draft, token).ConfigureAwait(false);
                context.WriteJson(result);
                return 0;
            });
            return command;
        }

        private Command CreateAutomationDefinitionChange(string name, string description)
        {
            var id = AutomationId();
            var version = AutomationVersion();
            var reason = new Option<string?>("--reason") { Description = "Reason recorded with the definition revision." };
            var command = new Command(name, description) { id, version, reason };
            SetAction(command, async (context, args, token) =>
            {
                using var client = context.Connect();
                var state = await client.GetAsync(AutomationsRoute, token).ConfigureAwait(false);
                var entry = FindAutomation(state, args.GetRequiredValue(id));
                var expectedVersion = args.GetValue(version) ?? entry.GetProperty("version").GetInt64();
                var definition = JsonObject.Create(entry.GetProperty("definition"))!;
                if (name == "rebind")
                    definition["taskTarget"] = ReplacementTarget(state, entry.GetProperty("definition"));
                else
                    definition["enabled"] = name == "enable";
                definition.Remove("triggerEpochUtc");
                definition["expectedVersion"] = expectedVersion;
                definition["reason"] = args.GetValue(reason);
                var result = await context.SendChangeAsync(client, HttpMethod.Post, AutomationsRoute + "/definitions",
                    definition, "the automation definition", token).ConfigureAwait(false);
                context.WriteJson(result);
                return 0;
            });
            return command;
        }

        private Command CreateAutomationOccurrenceCommand(string name, string description, string suffix)
        {
            var id = AutomationId();
            var version = AutomationVersion();
            var reason = new Option<string?>("--reason") { Description = "Reason recorded with the request." };
            var date = new Option<string?>("--date") { Description = "Observing date in yyyy-MM-dd format.", Required = true };
            var hour = new Option<string?>("--hour-start-utc") { Description = "Select one hour by its UTC start (ISO 8601)." };
            var runKey = new Option<string?>("--run-key") { Description = "Recorded run identity.", Required = true };
            var command = new Command(name, description) { id, version };
            if (name != "script-stop")
                command.Add(reason);
            if (name == "backfill")
            {
                command.Add(date);
                command.Add(hour);
            }
            if (name is "retry" or "script-stop")
                command.Add(runKey);
            SetAction(command, async (context, args, token) =>
            {
                var definitionId = args.GetRequiredValue(id);
                using var client = context.Connect();
                var expectedVersion = args.GetValue(version);
                if (expectedVersion is null)
                {
                    var state = await client.GetAsync(AutomationsRoute, token).ConfigureAwait(false);
                    expectedVersion = FindAutomation(state, definitionId).GetProperty("version").GetInt64();
                }
                object body = name switch
                {
                    "backfill" => new { expectedVersion, reportDate = AutomationDate(args.GetValue(date)), hourStartUtc = args.GetValue(hour), reason = args.GetValue(reason) },
                    "retry" => new { expectedVersion, previousRunKey = args.GetValue(runKey), reason = args.GetValue(reason) },
                    "script-stop" => new { expectedDefinitionVersion = expectedVersion, runKey = args.GetValue(runKey) },
                    _ => new { expectedVersion, reason = args.GetValue(reason) }
                };
                var result = await context.SendChangeAsync(client, HttpMethod.Post,
                    $"{AutomationsRoute}/definitions/{Uri.EscapeDataString(definitionId)}/{suffix}", body,
                    $"the automation {name} request", token).ConfigureAwait(false);
                context.WriteJson(result);
                return 0;
            });
            return command;
        }

        private Command CreateAutomationPreviewBackfillCommand()
        {
            var id = AutomationId();
            var version = AutomationVersion();
            var date = new Option<string?>("--date") { Description = "Observing date in yyyy-MM-dd format.", Required = true };
            var command = new Command("preview-backfill", "List the settled source windows available to backfill.") { id, version, date };
            SetAction(command, async (context, args, token) =>
            {
                var definitionId = args.GetRequiredValue(id);
                var reportDate = AutomationDate(args.GetValue(date));
                using var client = context.Connect();
                var state = await client.GetAsync(AutomationsRoute, token).ConfigureAwait(false);
                var expectedVersion = args.GetValue(version) ?? FindAutomation(state, definitionId).GetProperty("version").GetInt64();
                var route = FormattableString.Invariant(
                    $"{AutomationsRoute}/definitions/{Uri.EscapeDataString(definitionId)}/backfill?expectedVersion={expectedVersion}&reportDate={reportDate:yyyy-MM-dd}");
                context.WriteJson(await client.GetAsync(route, token).ConfigureAwait(false));
                return 0;
            });
            return command;
        }

        private Command CreateAutomationCaptureCommand(bool pause)
        {
            var action = pause ? "pause" : "resume";
            var force = ForceOption($"Confirm the capture {action} without asking.");
            var command = new Command(action + "-capture", pause
                ? "Pause capture before draining the meteor lane." : "Resume capture after the new meteor mode is effective.") { force };
            SetAction(command, async (context, args, token) =>
            {
                using var client = context.Connect();
                var summary = await client.GetAsync(SkyApiClient.OperationsRoute + "summary", token).ConfigureAwait(false);
                var control = summary.GetProperty("captureControl").GetProperty("value");
                if (!control.GetProperty("version").TryGetInt64(out var version))
                    throw new SkyProtocolException("CameraAgent did not return a capture admission version.");
                if (!args.GetValue(force) && !context.Confirm($"{(pause ? "Pause" : "Resume")} capture on this CameraAgent?", "--force"))
                    return (int)SkyExitCode.Refused;
                var result = await context.SendChangeAsync(client, HttpMethod.Post, SkyApiClient.OperationsRoute + "capture/" + action,
                    new { expectedVersion = version, reason = "Meteor-lane mode change" }, $"the capture {action}", token).ConfigureAwait(false);
                context.WriteJson(result);
                return 0;
            });
            return command;
        }

        private Command CreateAutomationBindSourceCommand()
        {
            var source = new Argument<string>("node") { Description = "Eligible source node ID from 'automation products'." };
            RejectOption(source);
            var force = ForceOption("Save the reviewed binding without a confirmation prompt.");
            var dryRun = new Option<bool>("--dry-run") { Description = "Review the binding and affected definitions without saving." };
            var command = new Command("bind-source", "Select or refresh the shared still-source provenance.") { source, force, dryRun };
            SetAction(command, async (context, args, token) =>
            {
                const string group = "nightlyProducts";
                using var client = context.Connect();
                var products = await client.GetAsync(AutomationsRoute + "/products", token).ConfigureAwait(false);
                var nodeId = args.GetRequiredValue(source);
                var choice = products.GetProperty("stillSources").GetProperty("sources").EnumerateArray()
                    .FirstOrDefault(item => SkyJson.Text(item, "nodeId") == nodeId);
                if (choice.ValueKind == JsonValueKind.Undefined)
                    throw new SkyCliUsageException("Choose an eligible published source from 'hvo-sky automation products'.");
                var state = await client.GetAsync<SkySettingsGroupState>($"{SkySettingsContract.Route}/{group}", token).ConfigureAwait(false);
                var request = new SkySettingsUpdateRequest(state.Version,
                    new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["nightlyProducts.sourceNodeId"] = JsonSerializer.SerializeToElement(nodeId) }, null);
                var preview = await ReadAutomationSettingsPreviewAsync(client, group, request, token).ConfigureAwait(false);
                if (args.GetValue(dryRun))
                {
                    context.WriteJson(new { source = preview.StillSource ?? choice, impact = preview.AffectedDefinitions });
                    return 0;
                }
                if (!context.Json)
                {
                    context.WriteJson(preview.StillSource ?? choice);
                    await WritePresetImpactAsync(context.Out, preview).ConfigureAwait(false);
                }
                if (!args.GetValue(force) && !context.Confirm("Save this still-source binding for the next CameraAgent start?", "--force"))
                    return (int)SkyExitCode.Refused;
                var result = await context.SendChangeAsync(client, HttpMethod.Put, $"{SkySettingsContract.Route}/{group}",
                    request, "the still-source binding", token).ConfigureAwait(false);
                context.WriteJson(result);
                return 0;
            });
            return command;
        }

        private static DateOnly AutomationDate(string? date) =>
            DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed : throw new SkyCliUsageException("Use an observing date in yyyy-MM-dd format.");

        private static Argument<string> AutomationId()
        {
            var id = new Argument<string>("id") { Description = "The automation definition identifier." };
            RejectOption(id);
            return id;
        }

        private static Option<long?> AutomationVersion() => new("--version") { Description = "Expected definition version. Defaults to the version just read." };

        private static JsonElement FindAutomation(JsonElement state, string id)
        {
            var entry = state.GetProperty("definitions").EnumerateArray().FirstOrDefault(item =>
                SkyJson.Text(item.GetProperty("definition"), "definitionId") == id);
            return entry.ValueKind == JsonValueKind.Object ? entry
                : throw new SkyCliOutcomeException($"No automation is named '{id}'.", SkyExitCode.Refused, "Refused");
        }

        private static string ReplacementTarget(JsonElement state, JsonElement definition)
        {
            var current = SkyJson.Text(definition, "taskTarget") ?? string.Empty;
            var task = SkyJson.Text(definition, "taskKind");
            var split = current.IndexOf(':', StringComparison.Ordinal);
            if (split < 1 || task is not ("TimeLapseGeneration" or "StillImageGeneration"))
                throw new SkyCliUsageException("Only time-lapse and still-product definitions can rebind a producer preset.");
            var prefix = current[..(split + 1)];
            var descriptor = state.GetProperty("registry").EnumerateArray()
                .FirstOrDefault(item => SkyJson.Text(item, "taskKind") == task);
            if (descriptor.ValueKind == JsonValueKind.Object && descriptor.GetProperty("available").GetBoolean())
            {
                foreach (var item in descriptor.GetProperty("targets").EnumerateArray())
                {
                    var target = item.GetString();
                    if (target is not null && target != current && target.StartsWith(prefix, StringComparison.Ordinal))
                        return target;
                }
            }
            throw new SkyCliOutcomeException("No active replacement preset is available. Restart CameraAgent after saving a replacement.",
                SkyExitCode.Refused, "Refused");
        }

        private static async Task<JsonElement> ReadAutomationDocumentAsync(SkyCliContext context, string path, CancellationToken token)
        {
            if (path == "-" && context.Host.IsInteractive)
                throw new SkyCliUsageException("Redirect a definition JSON document to standard input to use '-'.");

            try
            {
                var text = await ReadBoundedJsonTextAsync(context.Host, path, token).ConfigureAwait(false);
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    return document.RootElement.Clone();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
            {
                throw new SkyCliUsageException("The automation definition JSON could not be read.");
            }
            throw new SkyCliUsageException("The automation definition must be a JSON object.");
        }
    }

    internal static async Task<SkyAutomationSettingsPreview> ReadAutomationSettingsPreviewAsync(
        SkyApiClient client, string group, SkySettingsUpdateRequest request, CancellationToken token)
    {
        var preview = SkyApiClient.Read<SkyAutomationSettingsPreview>(await client.SendAsync(HttpMethod.Post,
            $"{SkySettingsContract.Route}/{Uri.EscapeDataString(group)}/preview", request, token).ConfigureAwait(false));
        if (!string.IsNullOrWhiteSpace(preview.Problem))
            throw new SkyCliOutcomeException(preview.Problem, SkyExitCode.Refused, "Refused");
        return preview;
    }

    private static async Task WritePresetImpactAsync(TextWriter writer, SkyAutomationSettingsPreview preview)
    {
        if (preview.AffectedDefinitions.Count == 0)
            return;
        await writer.WriteLineAsync("Rebind these definitions after restart. Frozen video jobs and retained occurrences keep their recorded provenance.");
        foreach (var item in preview.AffectedDefinitions)
            await writer.WriteLineAsync($"  {item.Name} ({item.DefinitionId}) · {item.Product}");
    }
}
