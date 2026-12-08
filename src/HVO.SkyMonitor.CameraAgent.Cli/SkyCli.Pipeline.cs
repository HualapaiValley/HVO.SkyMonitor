using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Cli.Client;

namespace HVO.SkyMonitor.CameraAgent.Cli;

internal static partial class SkyCli
{
    internal sealed partial class CommandBuilder
    {
        private const int MaximumPipelineReasonLength = 256;
        private const int MaximumPipelineDocumentBytes = 1024 * 1024;

        private Command CreatePipelineCommand() => new("pipeline", "Inspect, preview and manage CameraAgent processing graph revisions.")
        {
            CreatePipelineListCommand(),
            CreatePipelineShowCommand(export: false),
            CreatePipelineShowCommand(export: true),
            CreatePipelineCatalogCommand(),
            CreatePipelineDocumentCommand(create: false),
            CreatePipelineDocumentCommand(create: true),
            CreatePipelineValidateCommand(),
            CreatePipelineSelectionCommand("activate", "Select a validated graph revision for live captures."),
            CreatePipelineSelectionCommand("rollback", "Return to an earlier graph revision."),
            CreatePipelineSelectionCommand("retire", "Retire a graph revision that is no longer active.")
        };

        private Command CreatePipelineListCommand()
        {
            var command = new Command("list", "List stored graph revisions and the current registry version.");
            SetPipelineAction(command, async (context, _, token) =>
            {
                using var client = context.Connect();
                var result = await client.GetAsync(SkyPipelineRoutes.Registry, token).ConfigureAwait(false);
                if (context.Json)
                {
                    context.WriteJson(result);
                    return 0;
                }

                var registry = SkyApiClient.Read<SkyPipelineRegistry>(result);
                await context.Out.WriteLineAsync(FormattableString.Invariant(
                    $"Registry version {registry.StateVersion} · active {registry.ActiveRevisionId}")).ConfigureAwait(false);
                foreach (var revision in registry.Revisions)
                    await context.Out.WriteLineAsync($"{revision.RevisionId}  {revision.Name} / {revision.Revision}  {revision.Lifecycle}")
                        .ConfigureAwait(false);
                return 0;
            });
            return command;
        }

        private Command CreatePipelineShowCommand(bool export)
        {
            var id = PipelineRevisionId();
            var command = export
                ? new Command("export", "Write an importable graph JSON document to standard output.")
                : new Command("show", "Show the stored definition, metadata and lifecycle of a graph revision.");
            command.Add(id);
            SetPipelineAction(command, async (context, args, token) =>
            {
                var route = SkyPipelineRoutes.Revision(args.GetRequiredValue(id));
                using var client = context.Connect();
                var result = await client.GetAsync(route, token).ConfigureAwait(false);
                if (export)
                {
                    var detail = SkyApiClient.Read<SkyPipelineRevisionDetail>(result);
                    if (detail.Pipeline.ValueKind != JsonValueKind.Object)
                        throw new SkyProtocolException("CameraAgent's answer did not contain a stored pipeline.");

                    context.WriteJson(new { detail.State.Name, detail.State.Revision, detail.Pipeline });
                }
                else
                {
                    context.WriteJson(result);
                }
                return 0;
            });
            return command;
        }

        private Command CreatePipelineCatalogCommand()
        {
            var command = new Command("catalog", "Show registered step modules, option schemas and configured dependency metadata.");
            SetPipelineAction(command, async (context, _, token) =>
            {
                using var client = context.Connect();
                var catalog = await client.GetAsync(SkyPipelineRoutes.Catalog, token).ConfigureAwait(false);
                context.WriteJson(catalog);
                return 0;
            });
            return command;
        }

        private Command CreatePipelineDocumentCommand(bool create)
        {
            var file = new Argument<string>("file") { Description = "Graph JSON file, or '-' for standard input." };
            RejectOption(file, allowDash: true);
            var name = new Option<string?>("--name") { Description = "Override the graph name in the document." };
            var revision = new Option<string?>("--revision") { Description = "Override the revision label in the document." };
            var reason = PipelineReasonOption();
            var command = create
                ? new Command("create", "Create a draft graph revision from JSON.")
                : new Command("preview", "Compile and preview a candidate graph without saving.");
            command.Add(file);
            if (create)
            {
                command.Add(name);
                command.Add(revision);
                command.Add(reason);
            }

            SetPipelineAction(command, async (context, args, token) =>
            {
                var draft = await ReadPipelineDocumentAsync(context, args.GetRequiredValue(file), token).ConfigureAwait(false);
                if (!create)
                    return await PreviewPipelineAsync(context, draft, token).ConfigureAwait(false);

                draft = draft with
                {
                    Name = args.GetValue(name) ?? draft.Name,
                    Revision = args.GetValue(revision) ?? draft.Revision,
                    Reason = ReadPipelineReason(args.GetValue(reason) ?? draft.Reason)
                };
                if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.Revision))
                    throw new SkyCliUsageException("A graph name and revision label are required. Supply them in the document or with --name and --revision.");

                using var client = context.Connect();
                var result = await context.SendChangeAsync(client, HttpMethod.Post, SkyPipelineRoutes.Revisions, draft,
                    "the draft graph revision", token).ConfigureAwait(false);
                var created = SkyApiClient.Read<SkyPipelineRevision>(result);
                return Report(context, result, $"Created {created.RevisionId} ({created.Name} / {created.Revision}).");
            });
            return command;
        }

        private Command CreatePipelineValidateCommand()
        {
            var id = new Argument<string?>("revision-id")
            {
                Arity = ArgumentArity.ZeroOrOne,
                Description = "The stored revision ID to validate."
            };
            RejectOption(id);
            var file = new Option<string?>("--file") { Description = "Validate candidate JSON without saving. Use '-' for standard input." };
            var reason = PipelineReasonOption();
            var command = new Command("validate", "Validate a stored graph revision or compile a candidate without saving.")
                { id, file, reason };
            SetPipelineAction(command, async (context, args, token) =>
            {
                var revisionId = args.GetValue(id);
                var candidate = args.GetValue(file);
                var why = ReadPipelineReason(args.GetValue(reason));
                if ((candidate is null) == (revisionId is null) || (candidate is not null && why is not null))
                    throw new SkyCliUsageException("Supply a revision ID or --file. Use --reason only for a stored revision.");

                if (candidate is not null)
                {
                    var draft = await ReadPipelineDocumentAsync(context, candidate, token).ConfigureAwait(false);
                    return await PreviewPipelineAsync(context, draft, token).ConfigureAwait(false);
                }

                var route = SkyPipelineRoutes.Revision(revisionId!) + "/validate";
                using var client = context.Connect();
                var result = await context.SendChangeAsync(client, HttpMethod.Post, route,
                    new SkyPipelineLifecycleRequest(null, why), "validation of the graph revision", token).ConfigureAwait(false);
                var validated = SkyApiClient.Read<SkyPipelineRevision>(result);
                return Report(context, result, $"{validated.RevisionId} is {validated.Lifecycle}.");
            });
            return command;
        }

        private Command CreatePipelineSelectionCommand(string action, string description)
        {
            var id = PipelineRevisionId();
            var reason = PipelineReasonOption();
            var version = new Option<long?>("--expected-version")
            {
                Description = "Require this registry version. By default the command reads the current version before sending the change."
            };
            var command = new Command(action, description) { id, version, reason };
            SetPipelineAction(command, async (context, args, token) =>
            {
                var route = SkyPipelineRoutes.Revision(args.GetRequiredValue(id)) + "/" + action;
                var expectedVersion = args.GetValue(version);
                if (expectedVersion is <= 0)
                    throw new SkyCliUsageException("--expected-version must be a positive integer.");

                var why = ReadPipelineReason(args.GetValue(reason));
                using var client = context.Connect();
                if (expectedVersion is null)
                {
                    var state = await client.GetAsync(SkyPipelineRoutes.Registry, token).ConfigureAwait(false);
                    expectedVersion = SkyApiClient.Read<SkyPipelineRegistry>(state).StateVersion;
                }

                var result = await context.SendChangeAsync(client, HttpMethod.Post, route,
                    new SkyPipelineLifecycleRequest(expectedVersion, why), $"the graph {action} command", token).ConfigureAwait(false);
                var registry = SkyApiClient.Read<SkyPipelineRegistry>(result);
                return Report(context, result, FormattableString.Invariant(
                    $"Registry version {registry.StateVersion} · active {registry.ActiveRevisionId}"));
            });
            return command;
        }

        private static Argument<string> PipelineRevisionId()
        {
            var argument = new Argument<string>("revision-id") { Description = "The stored processing graph revision ID." };
            RejectOption(argument);
            return argument;
        }

        private static Option<string?> PipelineReasonOption() => new("--reason")
        {
            Description = $"Why, recorded with the graph command (at most {MaximumPipelineReasonLength} characters)."
        };

        private static string? ReadPipelineReason(string? reason)
        {
            if (reason?.Length > MaximumPipelineReasonLength)
                throw new SkyCliUsageException($"The reason takes at most {MaximumPipelineReasonLength} characters.");

            return string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        }

        private static async Task<int> PreviewPipelineAsync(SkyCliContext context, SkyPipelineDocument draft, CancellationToken token)
        {
            using var client = context.Connect();
            var preview = await client.SendAsync(HttpMethod.Post, SkyPipelineRoutes.Preview, draft, token).ConfigureAwait(false);
            context.WriteJson(preview);
            return 0;
        }

        private static async Task<SkyPipelineDocument> ReadPipelineDocumentAsync(
            SkyCliContext context, string path, CancellationToken token)
        {
            try
            {
                if (path == "-" && context.Host.IsInteractive)
                    throw new SkyCliUsageException("Redirect a graph JSON document to standard input to use '-'.");

                var text = await ReadBoundedJsonTextAsync(context.Host, path, token).ConfigureAwait(false);
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var wrapped = root.EnumerateObject().Any(static property =>
                        string.Equals(property.Name, "pipeline", StringComparison.OrdinalIgnoreCase));
                    var draft = wrapped
                        ? root.Deserialize<SkyPipelineDocument>(SkyApiClient.Json)
                        : ReadStandalonePipeline(root);
                    if (draft?.BuilderLayout is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
                        throw new SkyCliUsageException("x-builderLayout must be a JSON object or null.");

                    if (draft?.Pipeline.ValueKind == JsonValueKind.Object &&
                        draft.Pipeline.EnumerateObject().Any(static property =>
                            string.Equals(property.Name, "steps", StringComparison.OrdinalIgnoreCase) &&
                            property.Value.ValueKind == JsonValueKind.Array))
                        return draft;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new SkyCliUsageException("The graph JSON file could not be read.");
            }
            catch (JsonException)
            {
                throw new SkyCliUsageException("The graph document is not valid JSON for a processing pipeline.");
            }
            throw new SkyCliUsageException("The graph document must contain a pipeline object with a steps array.");
        }

        private static async Task<string> ReadBoundedJsonTextAsync(SkyCliHost host, string path, CancellationToken token)
        {
            if (path == "-")
            {
                using var stdin = host.OpenStandardInput();
                return await ReadAsync(stdin, token).ConfigureAwait(false);
            }

            using var file = File.OpenRead(path);
            return await ReadAsync(file, token).ConfigureAwait(false);

            static async Task<string> ReadAsync(Stream input, CancellationToken token)
            {
                var buffer = new byte[MaximumPipelineDocumentBytes + 1];
                var length = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token)
                    .ConfigureAwait(false);
                if (length > MaximumPipelineDocumentBytes)
                    throw new SkyCliUsageException("The JSON document is larger than 1 MiB.");

                using var reader = new StreamReader(new MemoryStream(buffer, 0, length, writable: false));
                return await reader.ReadToEndAsync(token).ConfigureAwait(false);
            }
        }

        private static SkyPipelineDocument ReadStandalonePipeline(JsonElement root)
        {
            if (!root.TryGetProperty("x-builderLayout", out var layout))
                return new SkyPipelineDocument(null, null, root.Clone());

            var pipeline = JsonObject.Create(root)!;
            pipeline.Remove("x-builderLayout");
            return new SkyPipelineDocument(null, null, JsonSerializer.SerializeToElement(pipeline),
                BuilderLayout: layout.ValueKind == JsonValueKind.Null ? null : layout.Clone());
        }

        private void SetPipelineAction(Command command, Func<SkyCliContext, ParseResult, CancellationToken, Task<int>> action)
            => SetAction(command, async (context, args, token) =>
            {
                try
                {
                    return await action(context, args, token).ConfigureAwait(false);
                }
                catch (SkyApiException error) when (error.Code == SkyPipelineRoutes.DisabledDependencyCode && error.Problem is not null)
                {
                    return ReportDisabledDependencies(context, error);
                }
            });

        private static int ReportDisabledDependencies(SkyCliContext context, SkyApiException error)
        {
            SkyPipelineDependencyProblem problem;
            try
            {
                problem = SkyApiClient.Read<SkyPipelineDependencyProblem>(error.Problem!.Value);
            }
            catch (SkyProtocolException)
            {
                return context.Fail(error);
            }
            var failure = context.Describe(error);
            if (context.Json)
            {
                context.WriteJson(new
                {
                    error = new
                    {
                        exitCode = (int)failure.Code,
                        failure.Kind,
                        failure.Message,
                        status = (int)error.StatusCode,
                        error.Code,
                        problem.DependencyPolicy,
                        problem.Conflicts
                    }
                });
            }
            else
            {
                context.Error.WriteLine(failure.Message);
                foreach (var conflict in problem.Conflicts)
                    context.Error.WriteLine($"  {conflict.DisabledNodeId} is required by {string.Join(", ", conflict.BlockingDependents)}.");
            }
            return (int)failure.Code;
        }
    }
}
