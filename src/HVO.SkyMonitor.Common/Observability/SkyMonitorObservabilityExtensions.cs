using System.Linq;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using HVO.Enterprise.Telemetry;
using HVO.Enterprise.Telemetry.Configuration;
using HVO.Enterprise.Telemetry.OpenTelemetry;
using HVO.Enterprise.Telemetry.Serilog;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.OpenTelemetry;

namespace HVO.SkyMonitor.Common.Observability;

/// <summary>
/// Provides shared observability helpers so we can remove Aspire service defaults.
/// </summary>
public static class SkyMonitorObservabilityExtensions
{
    private static readonly string[] ApplicationMeters =
    [
        "HVO.SkyMonitor.Authentication",
        "HVO.SkyMonitor.CameraAgent.Capture",
        "HVO.SkyMonitor.CameraAgent.CaptureControl",
        "HVO.SkyMonitor.CameraAgent.RawIngress",
        "HVO.SkyMonitor.CameraAgent.CaptureLanes",
        "HVO.SkyMonitor.CameraAgent.DeploymentLocation",
        "HVO.SkyMonitor.CameraAgent.ProcessingGraph",
        "HVO.SkyMonitor.CameraAgent.ReplayRunner",
        "HVO.SkyMonitor.CameraAgent.Transients",
        "HVO.SkyMonitor.CameraAgent.CausalSatellite",
        "HVO.SkyMonitor.CameraAgent.Calibration"
    ];
    private const string HealthEndpointPath = "/health";
    private const string AlivenessEndpointPath = "/alive";
    private static readonly HashSet<string> CatalogHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Kind", "CatalogId", "PackageVersion", "CatalogIdentitySource", "CatalogVersion", "SchemaVersion", "PreprocessingVersion",
        "DatabaseSha256", "RowCount", "DeepSkyObjectCount", "DeepSkyOutlineObjectCount"
    };
    private static readonly HashSet<string> RawIngressHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "PendingCount", "PendingBytes", "QuarantineCount", "QuarantineBytes"
    };
    private static readonly HashSet<string> CaptureLaneHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "LaneCount", "PendingCount", "PendingBytes", "LeasedCount", "QuarantineCount", "Reason",
        "RequiredQuarantinedLaneCount", "RequiredPressureLaneCount", "RequiredProcessingQuarantineCount", "OperationalFailureCount"
    };
    private static readonly HashSet<string> CaptureProcessingHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "PendingCount", "RetryCount", "TerminalCount", "OldestPendingAgeSeconds", "Reason",
        "LaneQuarantineTerminalCount", "ProcessingQuarantineCount", "MissingProductCount", "DurableStateUnavailable",
        "ReconciliationFailed", "ReplayTerminalCount", "ReplayRetryCount"
    };
    private static readonly HashSet<string> EnvironmentalAcquisitionHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "ConfiguredSourceCount", "RequiredSourceCount", "InitializedSourceCount",
        "FreshSourceCount", "StaleSourceCount", "MissingSourceCount", "FailingSourceCount",
        "OverduePollCount", "MaximumConsecutiveFailures", "StoredCount", "StoredBytes"
    };
    private static readonly HashSet<string> OrbitalElementsHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "Reason", "RecoveryAction", "Halted", "HaltHttpStatus", "ActiveRecordCount", "ActiveObjectCount",
        "NewestElementAgeSeconds", "OldestElementAgeSeconds", "ActivationAgeSeconds", "RetrievalAgeSeconds",
        "LastAttemptOutcome"
    };
    private static readonly HashSet<string> SpaceWeatherHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "Reason"
    };
    private static readonly HashSet<string> OperatorNotificationsHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Availability", "ReasonCode", "QueueDepth", "SmtpState", "WebhookState"
    };
    private static readonly HashSet<string> CalibrationLibraryHealthDataKeys = new(StringComparer.Ordinal)
    {
        "Required", "Active", "ActiveState", "StateVersion", "PendingAcquisitionState",
        "LastSelectionReason", "LastSelectionUtc", "BundleCount", "QuarantineCount",
        "LastActivationResult", "LastActivationUtc", "LastReconciliationResult", "LastReconciliationUtc"
    };

    /// <summary>
    /// Configures the shared HVO telemetry stack and OTLP export.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceVersion">
    /// The host build identity, normally its informational version (<c>&lt;version&gt;+&lt;revision&gt;</c>), reported by
    /// the telemetry startup line and the <c>service.version</c> resource attribute. A configured
    /// <c>Telemetry:ServiceVersion</c> takes precedence; when neither is present the version stays unset.
    /// </param>
    public static IHostApplicationBuilder AddSkyMonitorObservability(
        this IHostApplicationBuilder builder,
        string? serviceVersion = null)
        => AddSkyMonitorObservability(builder, serviceVersion, enableCollection: true);

    /// <summary>Configures the telemetry stack, with an option to leave only local console logging enabled.</summary>
    public static IHostApplicationBuilder AddSkyMonitorObservability(
        this IHostApplicationBuilder builder,
        string? serviceVersion,
        bool enableCollection)
        => AddSkyMonitorObservability(builder, serviceVersion, Environment.GetEnvironmentVariable, enableCollection);

    /// <summary>
    /// Configures observability, reading the OTLP environment variables that the log sink applies through
    /// <paramref name="getEnvironmentVariable"/>.
    /// </summary>
    internal static IHostApplicationBuilder AddSkyMonitorObservability(
        IHostApplicationBuilder builder,
        string? serviceVersion,
        Func<string, string?> getEnvironmentVariable,
        bool enableCollection = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var telemetrySection = builder.Configuration.GetSection("Telemetry");
        var resolvedServiceVersion = ResolveServiceVersion(telemetrySection["ServiceVersion"], serviceVersion);
        ConfigureSerilog(builder, resolvedServiceVersion, getEnvironmentVariable, enableCollection);
        if (!enableCollection)
        {
            return builder;
        }
        builder.Services.AddTelemetry(telemetrySection);
        if (resolvedServiceVersion is not null)
        {
            builder.Services.Configure<TelemetryOptions>(options => options.ServiceVersion = resolvedServiceVersion);
        }
        builder.Services.AddOpenTelemetryExport(options =>
        {
            if (resolvedServiceVersion is not null)
            {
                // The export package adds service.version only alongside a configured service name, so the resource
                // also carries it directly and keeps the build identity when OTEL_SERVICE_NAME is not set.
                options.ServiceVersion = resolvedServiceVersion;
                options.ResourceAttributes["service.version"] = resolvedServiceVersion;
            }
            // Preserve OTLP/HTTP signal paths using the collector's standard SDK environment settings.
            options.EnableTraceExport = false;
            options.EnableMetricsExport = false;
            options.EnableLogExport = false;
            options.EnableStandardMeters = true;
            foreach (var meter in ApplicationMeters) options.AdditionalMeterNames.Add(meter);
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.RawIngress");
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.CaptureControl");
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.CaptureLanes");
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.DeploymentLocation");
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.ProcessingGraph");
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.Transients");
            options.AdditionalActivitySources.Add("HVO.SkyMonitor.CameraAgent.Calibration");
            options.AdditionalActivitySources.Add(builder.Environment.ApplicationName);
        });

        var telemetry = builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics.AddMeter(ApplicationMeters).AddBoundedMetricViews())
            .WithTracing(tracing => tracing.SetSampler(CreateProductionSampler()));
        if (HasOtlpEndpointConfigured(builder.Configuration))
        {
            telemetry
                .WithTracing(tracing => tracing.AddOtlpExporter(exporter =>
                {
                    exporter.ExportProcessorType = ExportProcessorType.Batch;
                    exporter.TimeoutMilliseconds = BoundedExportTimeout(exporter.TimeoutMilliseconds);
                    var batch = exporter.BatchExportProcessorOptions;
                    batch.ExporterTimeoutMilliseconds = BoundedExportTimeout(batch.ExporterTimeoutMilliseconds);
                    batch.MaxQueueSize = Math.Min(batch.MaxQueueSize, 2048);
                    batch.MaxExportBatchSize = Math.Min(batch.MaxExportBatchSize, Math.Min(batch.MaxQueueSize, 512));
                }))
                .WithMetrics(metrics => metrics
                    .AddOtlpExporter((exporter, reader) =>
                    {
                        exporter.TimeoutMilliseconds = BoundedExportTimeout(exporter.TimeoutMilliseconds);
                        var periodic = reader.PeriodicExportingMetricReaderOptions;
                        periodic.ExportIntervalMilliseconds = Math.Clamp(periodic.ExportIntervalMilliseconds ?? 30_000, 15_000, 30_000);
                        periodic.ExportTimeoutMilliseconds = BoundedExportTimeout(periodic.ExportTimeoutMilliseconds);
                    }));
        }

        return builder;
    }

    private static int BoundedExportTimeout(int? configured) =>
        configured is > 0 and <= 5000 ? configured.Value : 5000;

    /// <summary>
    /// Adds the default SkyMonitor liveness health check and returns the builder for further customization.
    /// </summary>
    public static IHealthChecksBuilder AddSkyMonitorHealthChecks(this IServiceCollection services)
    {
        return services
            .AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);
    }

    /// <summary>
    /// Maps the default health endpoints when running in Development or Testing environments.
    /// </summary>
    public static WebApplication MapSkyMonitorHealthEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapHealthChecks(HealthEndpointPath, new HealthCheckOptions
        {
            ResponseWriter = WriteDetailedHealthResponse
        })
            .AllowAnonymous();

        app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("live"),
            ResponseWriter = WriteLivenessResponse
        })
            .AllowAnonymous();

        return app;
    }

    internal static Task WriteDetailedHealthResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var payload = new
        {
            status = report.Status.ToString(),
            duration = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                description = entry.Value.Description,
                duration = entry.Value.Duration.TotalMilliseconds,
                error = entry.Value.Exception is null ? null : "Health check failed.",
                tags = entry.Value.Tags,
                data = SelectHealthData(entry.Key, entry.Value.Data)
            })
        };

        return context.Response.WriteAsJsonAsync(payload);
    }

    private static Dictionary<string, object>? SelectHealthData(
        string checkName,
        IReadOnlyDictionary<string, object> data)
    {
        var allowedKeys = checkName switch
        {
            "catalog" => CatalogHealthDataKeys,
            "raw-ingress" => RawIngressHealthDataKeys,
            "capture-lanes" => CaptureLaneHealthDataKeys,
            "capture-processing" => CaptureProcessingHealthDataKeys,
            "environmental-acquisition" => EnvironmentalAcquisitionHealthDataKeys,
            "orbital-elements" => OrbitalElementsHealthDataKeys,
            "space-weather" => SpaceWeatherHealthDataKeys,
            "operator-notifications" => OperatorNotificationsHealthDataKeys,
            "calibration-library" => CalibrationLibraryHealthDataKeys,
            _ => null
        };
        return allowedKeys is null
            ? null
            : data.Where(pair => allowedKeys.Contains(pair.Key))
                .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
    }

    private static Task WriteLivenessResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var payload = new { status = report.Status.ToString() };
        return context.Response.WriteAsJsonAsync(payload);
    }

    private static bool HasOtlpEndpointConfigured(IConfiguration configuration)
    {
        return !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
    }

    /// <summary>Applies the shared scrape and export policy once, including when host and profile registrations compose.</summary>
    public static MeterProviderBuilder AddBoundedMetricViews(this MeterProviderBuilder metrics) =>
        metrics.ConfigureServices(services =>
        {
            if (services.Any(service => service.ServiceType == typeof(SkyMonitorMetricViews))) return;
            services.AddSingleton<SkyMonitorMetricViews>();
            services.ConfigureOpenTelemetryMeterProvider((provider, builder) =>
                provider.GetRequiredService<SkyMonitorMetricViews>().Configure(builder));
        });

    /// <summary>Samples one percent of new roots and inherits trusted in-process decisions.</summary>
    public static Sampler CreateProductionSampler()
    {
        var off = new AlwaysOffSampler();
        return new ParentBasedSampler(new TraceIdRatioBasedSampler(0.01),
            remoteParentSampled: off, remoteParentNotSampled: off);
    }

    internal static string? ResolveServiceVersion(string? configuredServiceVersion, string? buildServiceVersion)
        => !string.IsNullOrWhiteSpace(configuredServiceVersion)
            ? configuredServiceVersion
            : string.IsNullOrWhiteSpace(buildServiceVersion) ? null : buildServiceVersion;

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The created Serilog root logger owns and disposes its registered telemetry sink.")]
    private static void ConfigureSerilog(
        IHostApplicationBuilder builder,
        string? serviceVersion,
        Func<string, string?> getEnvironmentVariable,
        bool enableCollection)
    {
        var loggerConfiguration = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithTelemetry()
            .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture);

        const string cameraAgentCategory = "HVO.SkyMonitor.CameraAgent.Common";
        var configuredCategoryLevel = builder.Configuration[$"Logging:LogLevel:{cameraAgentCategory}"];
        if (Enum.TryParse<LogLevel>(configuredCategoryLevel, ignoreCase: true, out var categoryLevel))
        {
            ApplyCategoryLogLevel(loggerConfiguration, cameraAgentCategory, categoryLevel);
        }

        var endpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (enableCollection && !string.IsNullOrWhiteSpace(endpoint))
        {
            var serviceName = builder.Configuration["OTEL_SERVICE_NAME"] ?? builder.Environment.ApplicationName;
            var resourceAttributes = new Dictionary<string, object>
            {
                ["service.name"] = serviceName
            };
            if (serviceVersion is not null)
            {
                resourceAttributes["service.version"] = serviceVersion;
            }
            var telemetryLogger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.OpenTelemetry(
                    options =>
                    {
                        options.Endpoint = endpoint.TrimEnd('/') + "/v1/logs";
                        options.Protocol = OtlpProtocol.HttpProtobuf;
                        options.IncludedData = IncludedData.TraceIdField |
                            IncludedData.SpanIdField |
                            IncludedData.SourceContextAttribute;
                        options.ResourceAttributes = resourceAttributes;
                    },
                    KeepServiceVersion(getEnvironmentVariable, serviceVersion))
                .CreateLogger();
            loggerConfiguration.WriteTo.Sink(new SanitizedOpenTelemetryLogSink(telemetryLogger));
        }

        var logger = loggerConfiguration.CreateLogger();
        Log.Logger = logger;
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(logger, dispose: true);
    }

    /// <summary>
    /// Keeps the resolved <c>service.version</c> on the OTLP log resource. The log sink applies the OTLP environment
    /// variables after its options, and each <c>OTEL_RESOURCE_ATTRIBUTES</c> entry overwrites the key it names, so the
    /// resolved version is appended as the last entry. The endpoint, headers, service name and other resource
    /// attributes still come from the environment; without a resolved version the environment is read unchanged.
    /// </summary>
    private static Func<string, string?> KeepServiceVersion(
        Func<string, string?> getEnvironmentVariable,
        string? serviceVersion)
    {
        if (serviceVersion is null)
        {
            return getEnvironmentVariable;
        }

        var serviceVersionAttribute = "service.version=" + Uri.EscapeDataString(serviceVersion);
        return name =>
        {
            var value = getEnvironmentVariable(name);
            if (!string.Equals(name, "OTEL_RESOURCE_ATTRIBUTES", StringComparison.Ordinal))
            {
                return value;
            }
            return string.IsNullOrWhiteSpace(value) ? serviceVersionAttribute : value + "," + serviceVersionAttribute;
        };
    }

    internal static void ApplyCategoryLogLevel(
        LoggerConfiguration loggerConfiguration,
        string category,
        LogLevel level)
    {
        if (level == LogLevel.None)
        {
            loggerConfiguration.Filter.ByExcluding(logEvent =>
                logEvent.Properties.TryGetValue("SourceContext", out var source) &&
                source is ScalarValue { Value: string value } &&
                (string.Equals(value, category, StringComparison.Ordinal) ||
                 value.StartsWith(category + ".", StringComparison.Ordinal)));
            return;
        }

        loggerConfiguration.MinimumLevel.Override(category, level switch
        {
            LogLevel.Trace => LogEventLevel.Verbose,
            LogLevel.Debug => LogEventLevel.Debug,
            LogLevel.Information => LogEventLevel.Information,
            LogLevel.Warning => LogEventLevel.Warning,
            LogLevel.Error => LogEventLevel.Error,
            LogLevel.Critical => LogEventLevel.Fatal,
            _ => LogEventLevel.Information
        });
    }

    private static bool IsHealthRequest(PathString path)
    {
        return path.StartsWithSegments(HealthEndpointPath, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWithSegments(AlivenessEndpointPath, StringComparison.OrdinalIgnoreCase);
    }
}
