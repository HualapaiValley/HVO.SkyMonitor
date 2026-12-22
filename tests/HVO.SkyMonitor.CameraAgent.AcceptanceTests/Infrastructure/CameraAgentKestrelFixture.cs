using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using HVO.SkyMonitor.Common.Configuration;
using HVO.SkyMonitor.TestSupport;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using System.Net;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Operations;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Authorization;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;

internal sealed class CameraAgentKestrelFixture : IAsyncDisposable
{
    /// <summary>The override key that carries the opt-in environmental settings file to the host.</summary>
    private const string EnvironmentalSettingsKey = "HvoBrowserFixture:EnvironmentalSettingsPath";

    /// <summary>The one on-demand-capable environmental source the opt-in fixture configures.</summary>
    internal const string EnvironmentalSourceId = "browser-air-temperature";

    internal const string AgentId = "cameraagent-browser-acceptance";
    internal const string InstallationVerificationToken = "cameraagent-browser-verification-token";
    internal const string LifecycleControlToken = "cameraagent-browser-lifecycle-token";
    internal const string OwnerEmail = "owner@cameraagent.browser";
    internal const string OwnerPassword = "BrowserOwner!106";
    internal const string NonOwnerEmail = "viewer@cameraagent.browser";
    internal const string NonOwnerPassword = "BrowserViewer!106";

    private readonly string _root;
    private readonly CatalogFixtureInstallation _catalog;
    private readonly Dictionary<string, string?> _overrides;
    private readonly SiloInfrastructureFixture.Bucket _silo;
    private readonly Action<IServiceCollection>? _configureServices;
    private bool _preserveRoot;
    private bool _reloadConfigurationOnChange = true;
    private BrowserWebApplicationFactory? _factory;
    private HttpClient? _lifetimeClient;
    private int _restartPort;

    internal void PreservePortOnRestart() => _restartPort = BaseAddress.Port;

    private CameraAgentKestrelFixture(
        string root,
        CatalogFixtureInstallation catalog,
        Dictionary<string, string?> overrides,
        Action<IServiceCollection>? configureServices,
        SiloInfrastructureFixture.Bucket? installedBucket)
    {
        _root = root;
        _catalog = catalog;
        _overrides = overrides;
        _silo = installedBucket ?? SiloInfrastructureFixture.GetOrCreateBucket(root);
        _silo.Configure(overrides);
        _configureServices = configureServices;
    }

    internal Uri BaseAddress => _lifetimeClient?.BaseAddress
        ?? throw new InvalidOperationException("The Kestrel fixture has no base address.");

    internal string Root => _root;

    /// <summary>The operator settings file the host loads, as an installer deployment loads its own.</summary>
    internal string SettingsFilePath => Path.Combine(_root, DeploymentLocalSettings.FileName);

    internal string RecoverySocketPath => SocketPath(_root);

    /// <summary>The bytes Linux accepts for a filesystem socket address: sun_path is 108 with its terminator.</summary>
    internal const int MaximumSocketPathBytes = 107;

    private static string SocketPath(string root)
        => Path.Combine(root, "identity", OwnerRecoveryTransport.SocketFileName);

    /// <summary>
    /// Chooses a unique root whose recovery socket fits the platform limit. A long default temporary directory first
    /// gets a shorter root name, and then a root under /tmp. A scratch root is always the caller's choice and is never
    /// replaced, even when it is the temporary directory. Pass null for the default.
    /// </summary>
    internal static string ChooseRoot(string? scratchRoot, string defaultRoot)
    {
        var id = Guid.NewGuid().ToString("N");
        if (scratchRoot is not null) return Path.Combine(scratchRoot, ShortRootPrefix + id);
        var root = Path.Combine(defaultRoot, DefaultRootPrefix + id);
        if (OperatingSystem.IsWindows() || Fits(root)) return root;
        root = Path.Combine(defaultRoot, ShortRootPrefix + id);
        return Fits(root) ? root : Path.Combine(ShortTemporaryRoot, ShortRootPrefix + id);
    }

    /// <summary>Whether the root carries a name that <see cref="ChooseRoot"/> generates.</summary>
    internal static bool IsGeneratedRoot(string root)
        => Path.GetFileName(root) is var name && (name.StartsWith(ShortRootPrefix, StringComparison.Ordinal)
            || name.StartsWith(DefaultRootPrefix, StringComparison.Ordinal));

    /// <summary>
    /// Creates a private scratch directory for a test that passes it as the scratch root, so that the fixture stays
    /// inside the directory the test observes. It moves to /tmp when a fixture root and its socket would not fit in it.
    /// The caller deletes it.
    /// </summary>
    internal static DirectoryInfo CreateScratchDirectory(string prefix)
        => ScratchDirectoryFits(prefix, Path.GetTempPath())
            ? Directory.CreateTempSubdirectory(prefix)
            : CreateFallbackScratchDirectory(prefix);

    /// <summary>Whether a generated subdirectory of the temporary path leaves room for a fixture root and its socket.</summary>
    internal static bool ScratchDirectoryFits(string prefix, string temporaryPath)
        // CreateTempSubdirectory appends six characters.
        => OperatingSystem.IsWindows() || Fits(Path.Combine(temporaryPath, prefix + "XXXXXX", $"{ShortRootPrefix}{Guid.Empty:N}"));

    internal static DirectoryInfo CreateFallbackScratchDirectory(string prefix)
        => CreatePrivateDirectory(Path.Combine(ShortTemporaryRoot, $"{prefix}{Guid.NewGuid():N}"));

    private const string DefaultRootPrefix = "hvo-cameraagent-browser-";
    private const string ShortRootPrefix = "iv-";
    private const string ShortTemporaryRoot = "/tmp";

    private static bool Fits(string root) => Encoding.UTF8.GetByteCount(SocketPath(root)) <= MaximumSocketPathBytes;

    // The fallback parent is shared, so only this user may enter the root.
    private static DirectoryInfo CreatePrivateDirectory(string root)
        => OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(root)
            : Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    internal IServiceProvider Services => (_factory
        ?? throw new InvalidOperationException("The Kestrel fixture is not running.")).Services;

    internal static async Task<CameraAgentKestrelFixture> CreateAsync(
        Action<IServiceCollection>? configureServices = null,
        bool useCalibrationLibrary = false,
        bool requireOwnerPasswordReplacement = false,
        bool useEnvironmentalAcquisition = false,
        Func<string, Task>? prepareRoot = null,
        bool useTransientEvidence = false,
        string ownerPassword = OwnerPassword,
        string? scratchRoot = null,
        bool preserveRoot = false,
        string? productionCatalogRoot = null,
        IReadOnlyDictionary<string, string?>? settingsOverrides = null,
        bool reloadConfigurationOnChange = true,
        SiloInfrastructureFixture.Bucket? installedBucket = null,
        CancellationToken startupCancellation = default)
    {
        startupCancellation.ThrowIfCancellationRequested();
        var temporaryRoot = useCalibrationLibrary && Directory.Exists("/dev/shm")
            ? "/dev/shm"
            : Path.GetTempPath();
        var root = ChooseRoot(scratchRoot, temporaryRoot);
        CreatePrivateDirectory(root);
        CameraAgentKestrelFixture? fixture = null;
        CatalogFixtureInstallation? catalog = null;
        try
        {
            catalog = CatalogFixtureInstallation.Create(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "hyg-v44-subset.sqlite"),
                Path.Combine(root, "catalog"));
            var configPath = Path.Combine(root, "cameraagent.browser.json");
            var template = await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "cameraagent.browser.json"), startupCancellation).ConfigureAwait(false);
            var configured = template.Replace("__STORAGE_ROOT__", JsonSerializer.Serialize(root), StringComparison.Ordinal);
            if (useCalibrationLibrary)
            {
                var document = JsonNode.Parse(configured)?.AsObject()
                    ?? throw new InvalidDataException("The browser calibration fixture configuration is invalid.");
                document["module"] = JsonNode.Parse("""
                    {
                      "type": "VirtualSky",
                      "options": { "seed": 208, "maximumResults": 10 }
                    }
                    """);
                var sensor = document["rig"]!["sensor"]!.AsObject();
                sensor["name"] = "BrowserFixtureMono16";
                sensor["pixelFormat"] = "Mono16";
                sensor["strideBytes"] = 320;
                sensor["sensorRecipeVersion"] = "browser-fixture-mono16-v1";
                document["rig"]!["pipeline"]!["captureInterval"] = "00:00:10";
                document["rig"]!["readout"] = JsonNode.Parse("""
                    {
                      "roi": { "x": 0, "y": 0, "width": 160, "height": 120 },
                      "binX": 1,
                      "binY": 1,
                      "binningAlgorithm": "IdentityV1",
                      "pixelFormat": "Mono16",
                      "sampleDepthBits": 16,
                      "containerDepthBits": 16,
                      "packing": "ByteAligned",
                      "storedCodeTransform": "RightAlignedV1",
                      "levelCodeSpace": "NativeSample",
                      "blackLevel": 0,
                      "whiteLevel": 65535,
                      "strideBytes": 320,
                      "byteOrder": "LittleEndian",
                      "cfaPattern": "None"
                    }
                    """);
                configured = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
            await File.WriteAllTextAsync(configPath, configured, startupCancellation).ConfigureAwait(false);
            var provisioningRoot = Path.Combine(root, "provisioning");

            var overrides = new Dictionary<string, string?>
            {
                ["LocalIdentity:AdminEmail"] = OwnerEmail,
                ["LocalIdentity:AdminPassword"] = ownerPassword,
                ["LocalIdentity:AdminPasswordFile"] = string.Empty,
                ["LocalIdentity:AllowMissingAdminPassword"] = "false",
                ["LocalIdentity:DatabasePath"] = Path.Combine(root, "identity", "cameraagent_identity.db"),
                ["LocalIdentity:CookieName"] = "CameraAgent.Browser106.Auth",
                ["InstallationVerification:Token"] = InstallationVerificationToken,
                ["LifecycleControl:Token"] = LifecycleControlToken,
                ["Catalog:Root"] = catalog.Root,
                ["Catalog:RequiredCatalogId"] = "hyg-v44-fixture",
                ["Catalog:RequiredPackageKind"] = "Fixture",
                ["CameraAgent:ConfigFilePath"] = configPath,
                ["CameraAgent:RawIngressRoot"] = root,
                ["CameraAgent:RawIngressReserveBytes"] = "0",
                ["CameraAgent:TransientDetection:Mode"] = useTransientEvidence ? "Edge" : "Off",
                ["DeviceProvisioning:StateDirectory"] = provisioningRoot,
                ["Logging:LogLevel:Default"] = "Warning",
                ["Serilog:MinimumLevel:Default"] = "Warning"
            };

            if (settingsOverrides is not null)
                foreach (var setting in settingsOverrides) overrides[setting.Key] = setting.Value;

            if (productionCatalogRoot is not null)
            {
                overrides["Catalog:Root"] = productionCatalogRoot;
                overrides["Catalog:RequiredCatalogId"] = "hyg-v44-production";
                overrides["Catalog:RequiredPackageKind"] = "Production";
            }

            if (useEnvironmentalAcquisition)
            {
                // One on-demand-capable source, so the closed local automation registry publishes a target.
                // Every browser test builds its own root, config, and host, so this affects only its caller.
                var environmentalSettingsPath = Path.Combine(root, "cameraagent.browser.environmental.json");
                await WriteEnvironmentalSettingsAsync(environmentalSettingsPath).ConfigureAwait(false);
                overrides[EnvironmentalSettingsKey] = environmentalSettingsPath;
            }

            fixture = new CameraAgentKestrelFixture(root, catalog, overrides, configureServices, installedBucket)
            {
                _preserveRoot = preserveRoot,
                _reloadConfigurationOnChange = reloadConfigurationOnChange
            };
            if (prepareRoot is not null) await prepareRoot(root).ConfigureAwait(false);
            startupCancellation.ThrowIfCancellationRequested();
            await fixture.StartHostAsync(startupCancellation).ConfigureAwait(false);
            startupCancellation.ThrowIfCancellationRequested();
            if (!requireOwnerPasswordReplacement)
            {
                await CompleteOwnerBootstrapForExistingAcceptanceTestsAsync(fixture.Services, overrides["LocalIdentity:AdminEmail"]!)
                    .ConfigureAwait(false);
            }
            await SeedNonOwnerAsync(fixture.Services).ConfigureAwait(false);
            startupCancellation.ThrowIfCancellationRequested();
            return fixture;
        }
        catch (Exception startupFailure)
        {
            if (fixture is not null)
                await fixture.StopHostAsync(dispose: true, startupFailure).ConfigureAwait(false);
            else
            {
                catalog?.Dispose();
                await DeleteWithRetriesAsync(root).ConfigureAwait(false);
            }
            throw;
        }
    }

    internal async Task RestartWithoutPasswordAuthorityAsync()
    {
        await StopHostAsync().ConfigureAwait(false);
        _overrides["LocalIdentity:AdminPassword"] = string.Empty;
        _overrides["LocalIdentity:AdminPasswordFile"] = string.Empty;
        _overrides["LocalIdentity:AllowMissingAdminPassword"] = "true";
        await StartHostAsync().ConfigureAwait(false);
    }

    internal async Task RunWithHostStoppedAsync(Func<string, Task> action)
    {
        await StopHostAsync().ConfigureAwait(false);
        await action(_root).ConfigureAwait(false);
        await StartHostAsync().ConfigureAwait(false);
    }

    internal async Task RestartAsync()
    {
        await StopHostAsync().ConfigureAwait(false);
        await StartHostAsync().ConfigureAwait(false);
    }

    private async Task StartHostAsync(CancellationToken startupCancellation = default)
    {
        using var startup = new FixtureStartupCancellation(startupCancellation);
        var factory = new BrowserWebApplicationFactory(_root, _overrides, _silo, _configureServices, _reloadConfigurationOnChange, startup);
        factory.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, _restartPort);
            options.ListenUnixSocket(RecoverySocketPath, listen => listen.Protocols = HttpProtocols.Http1);
        });
        _factory = factory;
        try
        {
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false
            });
            var server = factory.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault(candidate =>
                Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Host == IPAddress.Loopback.ToString())
                ?? throw new InvalidOperationException("Kestrel did not publish its loopback address.");
            client.BaseAddress = new Uri(address, UriKind.Absolute);
            _lifetimeClient = client;
        }
        catch (Exception startupFailure)
        {
            await StopHostAsync(startupFailure: startupFailure).ConfigureAwait(false);
            throw;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Rethrow every failure after joining the worker and cleaning up, preserving the initiating exception first.")]
    private async Task StopHostAsync(bool dispose = false, Exception? startupFailure = null)
    {
        var failures = new List<Exception>();

        _lifetimeClient?.Dispose();
        _lifetimeClient = null;
        if (_factory is not null)
        {
            try
            {
                await _factory.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }

            // StopAsync can return with its token already spent. Even a failed disposal
            // must be followed by a join before releasing the worker's storage.
            try
            {
                await _factory.JoinCaptureAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                failures.Add(failure);
                // A faulted worker has exited, even if its own exception was a timeout.
                if (failure is TimeoutException && _factory.CaptureStillRunning)
                    _preserveRoot = true;
            }
            _factory = null;
        }
        SqliteConnection.ClearAllPools();
        if (dispose && !_preserveRoot)
        {
            try
            {
                _catalog.Dispose();
                await DeleteWithRetriesAsync(_root).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        if (failures.Count == 0) return;
        if (startupFailure is not null) failures.Insert(0, startupFailure);
        if (failures.Count == 1) ExceptionDispatchInfo.Throw(failures[0]);
        throw new AggregateException(failures);
    }

    private static Guid CreateDeterministicGuid(int index, byte kind)
    {
        Span<byte> bytes = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, index + 1);
        bytes[4] = kind;
        bytes[15] = 106;
        return new Guid(bytes);
    }

    internal static async Task<HttpResponseMessage> WaitForHealthAsync(HttpClient client, TimeSpan? pollingTimeout = null)
    {
        using var timeout = new CancellationTokenSource(pollingTimeout ?? TimeSpan.FromSeconds(20));
        HttpResponseMessage? latest = null;
        try
        {
            while (true)
            {
                var response = await client.GetAsync(new Uri("/health", UriKind.Relative), timeout.Token).ConfigureAwait(false);
                latest?.Dispose();
                latest = response;
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && latest is not null)
        {
            // Keep the last response and its diagnostics even if the deadline interrupts a later poll.
        }
        catch
        {
            latest?.Dispose();
            throw;
        }

        return latest;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "HttpClient takes ownership of its handler and the caller owns the returned client.")]
    internal async Task<HttpClient> CreateOwnerClientAsync(string password = OwnerPassword, string signInName = OwnerEmail)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            CookieContainer = new CookieContainer(),
            CheckCertificateRevocationList = true
        })
        {
            BaseAddress = BaseAddress
        };
        var succeeded = false;
        try
        {
            using var login = await client.GetAsync(new Uri("/Account/Login", UriKind.Relative)).ConfigureAwait(false);
            login.EnsureSuccessStatusCode();
            var token = OwnerBootstrapSession.ExtractAntiforgeryToken(
                await login.Content.ReadAsStringAsync().ConfigureAwait(false),
                "in-process fixture owner login form");
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["Input.Email"] = signInName,
                ["Input.Password"] = password,
                ["Input.RememberMe"] = "false",
                ["_handler"] = "login"
            });
            using var response = await client.PostAsync(new Uri("/Account/Login", UriKind.Relative), form).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            succeeded = true;
            return client;
        }
        finally
        {
            if (!succeeded)
            {
                client.Dispose();
            }
        }
    }

    private static async Task SeedNonOwnerAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (await users.FindByEmailAsync(NonOwnerEmail).ConfigureAwait(false) is not null)
        {
            return;
        }

        var result = await users.CreateAsync(new ApplicationUser
        {
            UserName = NonOwnerEmail,
            Email = NonOwnerEmail,
            EmailConfirmed = true,
            IsSiteOwner = false
        }, NonOwnerPassword).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Could not seed the browser non-owner: {string.Join(", ", result.Errors.Select(static error => error.Code))}");
        }
    }

    private static async Task CompleteOwnerBootstrapForExistingAcceptanceTestsAsync(IServiceProvider services, string ownerEmail)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var owner = await users.FindByEmailAsync(ownerEmail).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The browser acceptance owner was not seeded.");
        owner.PasswordChangeRequired = false;
        var result = await users.UpdateAsync(owner).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Could not prepare the browser acceptance owner: {string.Join(", ", result.Errors.Select(static error => error.Code))}");
        }
    }

    public ValueTask DisposeAsync() => new(StopHostAsync(dispose: true));

    private static async Task DeleteWithRetriesAsync(string path)
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                return;
            }
            catch (Exception exception) when (
                attempt < 9 && exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1))).ConfigureAwait(false);
            }
        }
        throw new IOException($"Acceptance fixture cleanup failed; retained path: {path}");
    }

    private sealed class BrowserWebApplicationFactory(
        string root,
        IReadOnlyDictionary<string, string?> overrides,
        SiloInfrastructureFixture.Bucket silo,
        Action<IServiceCollection>? configureServices,
        bool reloadConfigurationOnChange,
        FixtureStartupCancellation startup) : WebApplicationFactory<Program>
    {
        internal Task JoinCaptureAsync() => startup.JoinCaptureAsync();
        internal bool CaptureStillRunning => startup.CaptureTask?.Invoke() is { IsCompleted: false };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting(DeploymentLocalSettings.PathVariable, Path.Combine(root, DeploymentLocalSettings.FileName));
            if (!reloadConfigurationOnChange)
            {
                // The default app configuration's reload-on-change watchers are not released when a test host is
                // disposed; each keeps an inotify instance until the test process exits. A host that never reloads
                // its settings opts out here. Host settings are read before Program builds its configuration, so
                // this arrives as a host setting like the environment. Every path stays in the fixture root.
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            }
            // Program captures local Identity settings before WebApplicationFactory app overrides are applied.
            foreach (var setting in overrides.Where(static setting =>
                         setting.Key.StartsWith("LocalIdentity:", StringComparison.Ordinal) ||
                         string.Equals(setting.Key, "LifecycleControl:Token", StringComparison.Ordinal)))
            {
                builder.UseSetting(setting.Key, setting.Value);
            }
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(overrides);
                // Environmental sources carry an opaque options element, which flat key-value overrides
                // cannot express, so the opt-in settings arrive as a JSON file.
                if (overrides.TryGetValue(EnvironmentalSettingsKey, out var environmentalSettings) &&
                    !string.IsNullOrEmpty(environmentalSettings))
                {
                    configuration.AddJsonFile(environmentalSettings, optional: false, reloadOnChange: false);
                }
            });
            builder.ConfigureServices(services =>
            {
                silo.RegisterInstalledStorage(services);
                services.AddDataProtection()
                    .SetApplicationName("HVO.SkyMonitor.CameraAgent.AcceptanceTests")
                    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(root, "dataprotection")));
                services.RemoveAll<ICameraAgentStorageResolver>();
                services.AddSingleton<ICameraAgentStorageResolver>(
                    new FixedStorageResolver(new CameraAgentStorageLocation("raw-ingress", root)));
                if (startup.CanBeCanceled)
                {
                    // Warm-up owns a deadline and joins cooperative teardown before reporting expiry.
                    services.PostConfigure<HostOptions>(static options =>
                    {
                        var shutdownBound = TimeSpan.FromSeconds(5);
                        if (options.ShutdownTimeout == Timeout.InfiniteTimeSpan || options.ShutdownTimeout > shutdownBound)
                            options.ShutdownTimeout = shutdownBound;
                    });
                    services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(provider =>
                    {
                        startup.Attach(provider);
                        return startup;
                    }));
                }
                configureServices?.Invoke(services);
            });
        }
    }

    // The generic host links ApplicationStopping to its startup token. Release the registration
    // as soon as CreateClient returns so shutdown remains owned by the fixture.
    internal sealed class FixtureStartupCancellation(CancellationToken deadline) : IHostedService, IDisposable
    {
        private CancellationTokenRegistration _registration;

        internal bool CanBeCanceled => deadline.CanBeCanceled;

        private IServiceProvider? _services;
        internal Func<Task?>? CaptureTask { get; set; }
        internal TaskCompletionSource JoiningCapture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Attach(IServiceProvider services)
        {
            _services = services;
            _registration = deadline.UnsafeRegister(static state => ((IHostApplicationLifetime)state!).StopApplication(),
                services.GetRequiredService<IHostApplicationLifetime>());
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // All hosted services have been constructed. Retain the worker even when a later
            // StartAsync fails and the factory never exposes a live service provider.
            var capture = _services!.GetServices<IHostedService>().OfType<CameraCaptureService>().Single();
            CaptureTask = () => capture.ExecuteTask;
            _services = null;
            return Task.CompletedTask;
        }

        internal Task JoinCaptureAsync()
        {
            if (CaptureTask?.Invoke() is not { } worker) return Task.CompletedTask;
            var join = JoinWorkerAsync(worker);
            JoiningCapture.TrySetResult();
            return join;
        }

        internal static async Task JoinWorkerAsync(Task worker)
        {
            try
            {
                await worker.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (worker.IsCanceled)
            {
                // A worker canceled by host stop has finished. Propagate faults and join timeouts.
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => _registration.Dispose();
    }

    private static async Task WriteEnvironmentalSettingsAsync(string path)
    {
        var settings = new JsonObject
        {
            ["CameraAgent"] = new JsonObject
            {
                ["EnvironmentalAcquisition"] = new JsonObject
                {
                    ["Enabled"] = true,
                    ["MaximumConcurrency"] = 2,
                    ["QueueCapacity"] = 32,
                    ["Sources"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["Id"] = EnvironmentalSourceId,
                            ["Type"] = "VirtualEnvironment",
                            ["Kind"] = "AirTemperature",
                            ["Required"] = false,
                            ["Triggers"] = new JsonArray("Periodic", "OnDemand"),
                            ["ScheduleEpochUtc"] = "2026-01-15T08:00:00Z",
                            ["PeriodSeconds"] = 3600,
                            ["EveryNthCapture"] = 3,
                            ["ValidForSeconds"] = 120,
                            ["StaleAfterSeconds"] = 45,
                            ["Options"] = new JsonObject
                            {
                                ["Seed"] = 209,
                                ["EpochUtc"] = "2026-01-15T08:00:00Z",
                                ["NumericValue"] = 12.5,
                                ["NoiseAmplitude"] = 0.25,
                                ["Uncertainty"] = 0.1,
                                ["Quality"] = "Good",
                                ["Mode"] = "Normal",
                                ["DelayMilliseconds"] = 0,
                                ["AlgorithmVersion"] = "virtual-environment-source-v1"
                            }
                        }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(
            path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
    }

    private sealed class FixedStorageResolver(CameraAgentStorageLocation location) : ICameraAgentStorageResolver
    {
        public ValueTask<IReadOnlyList<CameraAgentStorageLocation>> GetStorageLocationsAsync(
            CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<CameraAgentStorageLocation>>([location]);

        public ValueTask<CameraAgentStorageLocation?> ResolveAliasAsync(
            string storageAlias,
            CancellationToken cancellationToken) => ValueTask.FromResult<CameraAgentStorageLocation?>(
                storageAlias == location.Alias ? location : null);
    }
}
