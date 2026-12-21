using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.CameraAgent.Modules.Zwo;

[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The gate remains valid so repeated concurrent DisposeAsync calls are idempotent.")]
[SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Native cleanup is best-effort and must not hide the primary capture or initialization failure.")]
public sealed class ZwoAsiCameraModule :
    ICameraModule,
    ICameraSetpointController,
    ICameraBoundExposureCapture,
    ICameraModuleConfigurationPreflight
{
    private const string SupportedSdkMajorMinor = "1.41";
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly TimeProvider _timeProvider;
    private readonly Func<string, IAsiNativeApi> _nativeApiFactory;
    private readonly Func<string, string?> _environmentVariableResolver;
    private readonly SemaphoreSlim _nativeGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCancellation = new();
    private IAsiNativeApi? _native;
    private CameraModuleConfig? _configuration;
    private ZwoAsiCameraModuleOptions? _options;
    private AsiCameraInfo? _camera;
    private Dictionary<AsiControlType, AsiControlCaps>? _controls;
    private ResolvedSensorReadout? _readout;
    private int _cameraId = -1;
    private bool _cameraOpen;
    private bool _exposureActive;
    private bool _disposed;
    private TimeSpan _effectiveExposure;
    private double _effectiveGain;
    private double _effectiveOffset;
    private DateTimeOffset? _setpointAppliedUtc;

    public ZwoAsiCameraModule(TimeProvider timeProvider)
        : this(timeProvider, path => AsiNativeApi.Load(path), Environment.GetEnvironmentVariable)
    {
    }

    internal ZwoAsiCameraModule(
        TimeProvider timeProvider,
        Func<string, IAsiNativeApi> nativeApiFactory,
        Func<string, string?> environmentVariableResolver)
    {
        _timeProvider = timeProvider;
        _nativeApiFactory = nativeApiFactory;
        _environmentVariableResolver = environmentVariableResolver;
    }

    private ExposureAttemptKey? _lastBoundAttempt;

    public string Id { get; } = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
    public string DisplayName => "ZWO ASI Camera";
    public string ModuleType => "ZwoAsi";
    public CameraModuleCapabilities Capabilities =>
        CameraModuleCapabilities.StillFrames |
        CameraModuleCapabilities.AdaptiveExposure |
        CameraModuleCapabilities.AdaptiveGain;

    void ICameraModuleConfigurationPreflight.ValidateConfiguration(CameraModuleConfig configuration)
        => _ = BindAndValidate(configuration);

    public Task InitializeAsync(CameraModuleConfig config, CancellationToken cancellationToken)
        => InitializeCoreAsync(config, null, cancellationToken);

    Task ICameraBoundExposureCapture.InitializeBoundAsync(
        CameraModuleConfig configuration, Func<string, CancellationToken, ValueTask> fenceAttachment,
        CancellationToken cancellationToken)
        => InitializeCoreAsync(configuration, fenceAttachment, cancellationToken);

    private async Task InitializeCoreAsync(
        CameraModuleConfig config, Func<string, CancellationToken, ValueTask>? fenceAttachment,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        var validated = BindAndValidate(config);
        ValidatePlatform();

        await _nativeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            CleanupNative();
            cancellationToken.ThrowIfCancellationRequested();

            var runtime = ResolveRuntimeConfiguration(validated.Options);
            try
            {
                try
                {
                    _native = _nativeApiFactory(runtime.LibraryPath);
                }
                catch
                {
                    throw new InvalidOperationException("The configured ASI SDK library could not be loaded or bound.");
                }
                ValidateSdkVersion(_native.GetSdkVersion());
                var selected = SelectCamera(_native, runtime.Serial, validated.Options.ExpectedModel, cancellationToken);
                _cameraId = selected.CameraId;
                try
                {
                    _native.OpenCamera(_cameraId);
                    _cameraOpen = true;
                    _native.InitializeCamera(_cameraId);
                }
                catch (AsiException ex)
                {
                    throw CreateInitializationException(ex.ErrorCode);
                }
                cancellationToken.ThrowIfCancellationRequested();

                if (config.CenteredExposure is not null || fenceAttachment is not null)
                {
                    var verifiedSerial = _native.GetSerialNumber(_cameraId);
                    if (!verifiedSerial.AsSpan().SequenceEqual(runtime.Serial))
                        throw new InvalidOperationException("The ASI device identity changed while attaching.");
                    if (_native.GetExposureStatus(_cameraId) == AsiExposureStatus.Working)
                        throw new InvalidOperationException("A prior ASI exposure is still active.");
                    if (fenceAttachment is not null)
                        await fenceAttachment("zwo-serial-sha256:" + Convert.ToHexString(SHA256.HashData(verifiedSerial)),
                            cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var controls = _native.GetControlCapabilities(_cameraId)
                    .ToDictionary(control => control.Type);
                ValidateCameraAndControls(config, validated.Options, selected, validated.Readout, controls);

                _configuration = config;
                _options = validated.Options;
                _camera = selected;
                _readout = validated.Readout;
                _controls = controls;

                var initial = config.Rig.Pipeline.Envelope?.DayDefaults is { } defaults
                    ? new CaptureSetpoint(defaults.Exposure, defaults.Gain, null, null)
                    : new CaptureSetpoint(config.Rig.Pipeline.DayExposure, config.Rig.Pipeline.DayGain, null, null);
                _lastBoundAttempt = null;
                if (config.CenteredExposure is null)
                {
                    ApplySetpointCore(initial, CancellationToken.None);
                }
                SetAndRequireReadback(AsiControlType.Offset, validated.Options.Offset);
                SetAndRequireReadback(AsiControlType.BandwidthOverload, validated.Options.UsbBandwidth);
                SetOptionalBooleanControl(AsiControlType.HighSpeedMode, false);
                SetOptionalBooleanControl(AsiControlType.Flip, false);
                SetOptionalBooleanControl(AsiControlType.MonoBin, validated.Options.MonoBin);

                var profile = validated.Readout.Profile;
                var layout = validated.Readout.Layout;
                _native.SetRoiFormat(_cameraId, layout.Width, layout.Height, profile.BinX, AsiImageType.Raw16);
                _native.SetStartPosition(_cameraId, profile.Roi.X / profile.BinX, profile.Roi.Y / profile.BinY);
                SetOptionalBooleanControl(AsiControlType.HardwareBin, validated.Options.HardwareBin);
                ValidateRoiReadback(validated.Readout);
            }
            catch
            {
                CleanupNative();
                throw;
            }
        }
        finally
        {
            _nativeGate.Release();
        }
    }

    public async ValueTask<DateTimeOffset> ApplySetpointAsync(
        CaptureSetpoint setpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setpoint);
        await _nativeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            if (_configuration!.CenteredExposure is not null)
                throw new InvalidOperationException("Centered exposure settings require a reserved acquisition attempt.");
            return ApplySetpointCore(setpoint, CancellationToken.None);
        }
        finally
        {
            _nativeGate.Release();
        }
    }

    public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken)
        => CaptureCoreAsync(request, null, cancellationToken);

    public bool EnforcesBoundStartLimit => true;

    public Task<CaptureResult> CaptureBoundAsync(
        ExposureAttemptKey attempt, CaptureRequest request, CancellationToken cancellationToken)
        => CaptureCoreAsync(request, attempt, cancellationToken);

    private async Task<CaptureResult> CaptureCoreAsync(
        CaptureRequest request, ExposureAttemptKey? attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Mode != CaptureMode.Still)
        {
            throw new NotSupportedException("The ZWO ASI module supports still captures only.");
        }

        using var captureCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _disposeCancellation.Token);
        var captureToken = captureCancellation.Token;
        await _nativeGate.WaitAsync(captureToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            var native = _native!;
            var readout = _readout!;
            var options = _options!;
            if (_configuration!.CenteredExposure is { } centered)
            {
                if (attempt is null || request.RequestedSetpoint is null ||
                    attempt.Camera != new CameraKey(_configuration.AgentId!, centered.CameraId) ||
                    _lastBoundAttempt is { } prior && prior.RunId == attempt.RunId && prior.Ordinal >= attempt.Ordinal)
                {
                    throw new InvalidOperationException("Centered exposure requires a fresh attempt and explicit settings.");
                }

                // The SDK calls are synchronous under the native gate. A prior process may have left an exposure running.
                if (native.GetExposureStatus(_cameraId) == AsiExposureStatus.Working)
                    throw new InvalidOperationException("A prior ASI exposure is still active.");
                _lastBoundAttempt = attempt;
                captureToken.ThrowIfCancellationRequested();
                request.RequireOpenBoundStart(_timeProvider.GetUtcNow());
            }
            else if (attempt is not null)
            {
                throw new InvalidOperationException("A bound attempt requires the centered exposure profile.");
            }

            if (request.RequestedSetpoint is { } requestedSetpoint)
            {
                ApplySetpointCore(requestedSetpoint, attempt is null ? CancellationToken.None : captureToken);
            }

            var exposureStartedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            var captureStartedTimestamp = _timeProvider.GetTimestamp();
            if (attempt is null)
            {
                native.StartExposure(_cameraId, dark: false);
                _exposureActive = true;
            }
            var timeout = AddChecked(_effectiveExposure, options.CaptureTimeoutMargin);
            DateTimeOffset exposureEndedUtc = default;
            long exposureEndedTimestamp = default;
            byte[] pixels;
            try
            {
                if (attempt is not null)
                {
                    captureToken.ThrowIfCancellationRequested();
                    exposureStartedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                    request.RequireOpenBoundStart(exposureStartedUtc, _setpointAppliedUtc);
                    _exposureActive = true;
                    native.StartExposure(_cameraId, dark: false);
                }

                while (true)
                {
                    captureToken.ThrowIfCancellationRequested();
                    if (_timeProvider.GetElapsedTime(captureStartedTimestamp) >= timeout)
                    {
                        throw new TimeoutException("The ASI still exposure exceeded its configured monotonic deadline.");
                    }

                    var status = native.GetExposureStatus(_cameraId);
                    if (status == AsiExposureStatus.Success)
                    {
                        exposureEndedTimestamp = _timeProvider.GetTimestamp();
                        exposureEndedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                        break;
                    }
                    if (status != AsiExposureStatus.Working)
                    {
                        throw new InvalidOperationException($"ASI still exposure failed with status {status}.");
                    }

                    await Task.Delay(options.PollInterval, _timeProvider, captureToken).ConfigureAwait(false);
                }

                captureToken.ThrowIfCancellationRequested();
                if (_timeProvider.GetElapsedTime(captureStartedTimestamp) >= timeout)
                {
                    throw new TimeoutException("The ASI still exposure exceeded its configured monotonic deadline before readout.");
                }

                var byteCount = checked((int)readout.Layout.ByteLength);
                pixels = GC.AllocateUninitializedArray<byte>(byteCount);
                unsafe
                {
                    fixed (byte* pointer = pixels)
                    {
                        // The SDK call is synchronous; the native gate and frame buffer remain owned until it returns.
                        native.GetDataAfterExposure(_cameraId, (IntPtr)pointer, byteCount);
                    }
                }
                _exposureActive = false;
            }
            catch
            {
                AbortActiveExposureAfterFailure();
                throw;
            }
            if (_configuration.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack)
                CheckStoredCodes(pixels, readout.Profile);
            var readoutCompletedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            var processingLatency = _timeProvider.GetElapsedTime(exposureEndedTimestamp);
            var temperatureC = ReadTemperature();
            var frame = new CameraFrame(
                exposureStartedUtc,
                readout.Layout.Width,
                readout.Layout.Height,
                readout.Layout.PixelFormat,
                pixels,
                new FrameMetadata(
                    _effectiveExposure,
                    _effectiveGain,
                    temperatureC,
                    SourceId: _camera!.Model,
                    Offset: _effectiveOffset),
                readout.Layout.StrideBytes)
            {
                Layout = readout.Layout
            };
            var nextSetpoint = new CaptureSetpoint(_effectiveExposure, _effectiveGain, null, null);
            return new CaptureResult(frame, nextSetpoint, processingLatency, CaptureMode.Still, false)
            {
                AcquisitionTiming = new CaptureAcquisitionTiming(
                    exposureStartedUtc,
                    exposureEndedUtc,
                    readoutCompletedUtc)
                {
                    SetpointAppliedUtc = _setpointAppliedUtc
                }
            };
        }
        finally
        {
            _nativeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeCancellation.CancelAsync().ConfigureAwait(false);
        await _nativeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            CleanupNative(throwCloseFailure: true);
        }
        finally
        {
            _nativeGate.Release();
        }
    }

    private static ValidatedConfiguration BindAndValidate(CameraModuleConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.ModuleOptions is not { } element || element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("ZWO ASI module options are required.", nameof(configuration));
        }

        var options = element.Deserialize<ZwoAsiCameraModuleOptions>(SerializerOptions)
            ?? throw new ArgumentException("ZWO ASI module options are invalid.", nameof(configuration));
        if (!IsValidEnvironmentVariableName(options.LibraryPathEnvironmentVariable))
        {
            throw new ArgumentException("The ASI SDK library-path environment-variable name is required.", nameof(configuration));
        }
        if (string.IsNullOrWhiteSpace(options.ExpectedModel) || options.ExpectedModel.Length > 63 ||
            !options.ExpectedModel.StartsWith("ASI", StringComparison.Ordinal) ||
            options.ExpectedModel.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not (' ' or '-' or '_')))
        {
            throw new ArgumentException("The expected ASI camera model must fit the SDK model field.", nameof(configuration));
        }
        if (options.ExpectedModel is not ("ASI676MC" or "ASI178MC") && !options.UseUnvalidatedCameraAtOwnRisk)
        {
            throw new NotSupportedException("An unvalidated ASI model requires explicit owner use-at-own-risk acknowledgement.");
        }
        if (!IsValidEnvironmentVariableName(options.CameraSerialEnvironmentVariable))
        {
            throw new ArgumentException("The ASI camera-serial environment-variable name is required.", nameof(configuration));
        }
        if (options.Offset < 0 || options.UsbBandwidth is < 0 or > 100 ||
            options.PollInterval <= TimeSpan.Zero || options.PollInterval > TimeSpan.FromSeconds(1) ||
            options.CaptureTimeoutMargin < TimeSpan.Zero || options.CaptureTimeoutMargin > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(configuration), "ASI control and timing options are outside supported bounds.");
        }
        if (options.MonoBin || options.HardwareBin)
        {
            throw new NotSupportedException("The first supported ZWO ASI mode requires mono-bin and hardware-bin to remain disabled.");
        }

        var readout = configuration.Rig.Readout is { } profile
            ? SensorReadoutResolver.Resolve(configuration.Rig.Sensor, profile)
            : throw new ArgumentException("The ZWO ASI module requires an explicit physical sensor readout.", nameof(configuration));
        ValidateConfiguredProfile(configuration.Rig.Sensor, readout,
            configuration.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack);
        return new ValidatedConfiguration(options, readout);
    }

    private static void ValidateConfiguredProfile(
        SensorProfile sensor,
        ResolvedSensorReadout readout,
        bool registeredStack)
    {
        var profile = readout.Profile;
        // Never infer the ADC mapping from a model name or the SDK bit depth.
        var supportedCodes = registeredStack
            ? profile.StoredCodeTransform is FrameStoredCodeTransform.LeftShiftedV1 or FrameStoredCodeTransform.RightAlignedV1 &&
              profile.LevelCodeSpace == FrameLevelCodeSpace.NativeSample &&
              profile.BlackLevel is >= 0 && profile.WhiteLevel > profile.BlackLevel &&
              profile.WhiteLevel <= (1 << profile.SampleDepthBits) - 1
            : profile.StoredCodeTransform == FrameStoredCodeTransform.OpaqueContainerV1 &&
              profile.LevelCodeSpace == FrameLevelCodeSpace.StoredContainer &&
              profile.BlackLevel == 0 && profile.WhiteLevel == 65535;
        var color = sensor.ColorMode == SensorColorMode.Color;
        var pixelFormat = color ? CameraPixelFormat.BayerRggb16 : CameraPixelFormat.Mono16;
        if (sensor.WidthPixels < 1 || sensor.HeightPixels < 1 ||
            readout.Layout.ByteLength > int.MaxValue ||
            !double.IsFinite(sensor.PixelSizeMicrons) || sensor.PixelSizeMicrons <= 0 ||
            sensor.ColorMode is not (SensorColorMode.Color or SensorColorMode.Mono) ||
            sensor.PixelFormat != pixelFormat ||
            sensor.ResponseMode != (color ? SensorResponseMode.BayerRaw : SensorResponseMode.Monochrome) ||
            sensor.SimulationResponse is not null ||
            sensor.StrideBytes != readout.Layout.StrideBytes || sensor.ByteOrder != SampleByteOrder.LittleEndian ||
            profile.Roi != new SensorCrop(0, 0, sensor.WidthPixels, sensor.HeightPixels) ||
            profile.BinX != 1 || profile.BinY != 1 ||
            profile.BinningAlgorithm != FrameBinningAlgorithm.IdentityV1 ||
            profile.PixelFormat != pixelFormat ||
            profile.SampleDepthBits is < 1 or > 16 ||
            profile.ContainerDepthBits != 16 || profile.Packing != FrameSamplePacking.ByteAligned ||
            profile.ByteOrder != SampleByteOrder.LittleEndian ||
            profile.CfaPattern != (color ? ColorFilterArrayPattern.Rggb : ColorFilterArrayPattern.None) ||
            (color && (profile.CfaOriginX != 0 || profile.CfaOriginY != 0)) ||
            (!color && (profile.CfaOriginX is not null || profile.CfaOriginY is not null)) ||
            profile.StrideBytes is not { } stride || (long)stride != (long)sensor.WidthPixels * 2 ||
            !supportedCodes)
        {
            throw new NotSupportedException(
                registeredStack
                    ? "Registered ASI requires full-frame bin-1 RAW16 with characterized alignment and native black and white levels."
                    : "The configured ASI mode must be full-frame bin-1 RAW16 mono or RGGB with an opaque stored-container mapping.");
        }
    }

    private static void CheckStoredCodes(byte[] pixels, SensorReadoutProfile profile)
    {
        var unused = profile.StoredCodeTransform == FrameStoredCodeTransform.LeftShiftedV1
            ? (1 << (16 - profile.SampleDepthBits)) - 1
            : ushort.MaxValue << profile.SampleDepthBits;
        foreach (var code in MemoryMarshal.Cast<byte, ushort>(pixels))
            if ((code & unused) != 0)
                throw new InvalidDataException("ASI RAW16 data contradicts the configured ADC alignment.");
    }

    private static void ValidatePlatform()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("The ZWO ASI module currently supports Linux only.");
        }
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            throw new PlatformNotSupportedException("The ZWO ASI module requires a Linux x64 or ARM64 LP64 process.");
        }
        AsiAbi.Validate();
    }

    private static void ValidateSdkVersion(string value)
    {
        var numbers = new List<int>(2);
        var current = 0;
        var hasDigits = false;
        foreach (var character in value)
        {
            if (char.IsAsciiDigit(character))
            {
                current = checked(current * 10 + character - '0');
                hasDigits = true;
            }
            else if (hasDigits)
            {
                numbers.Add(current);
                current = 0;
                hasDigits = false;
                if (numbers.Count == 2)
                {
                    break;
                }
            }
        }
        if (hasDigits && numbers.Count < 2)
        {
            numbers.Add(current);
        }
        if (numbers.Count < 2 || numbers[0] != 1 || numbers[1] != 41)
        {
            throw new NotSupportedException($"The ZWO ASI module requires SDK V{SupportedSdkMajorMinor} major/minor compatibility.");
        }
    }

    private static AsiCameraInfo SelectCamera(
        IAsiNativeApi native,
        ReadOnlySpan<byte> expectedSerial,
        string expectedModel,
        CancellationToken cancellationToken)
    {
        var count = native.GetCameraCount();
        if (count is < 0 or > 256)
        {
            throw new InvalidOperationException("The ASI SDK returned an invalid connected-camera count.");
        }
        var matches = new List<AsiCameraInfo>();
        AsiErrorCode? nonDisconnectProbeError = null;
        AsiErrorCode? disconnectProbeError = null;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AsiCameraInfo camera;
            try
            {
                camera = native.GetCameraProperty(index);
            }
            catch (AsiException ex)
            {
                RecordSelectionProbeError(ex.ErrorCode, ref nonDisconnectProbeError, ref disconnectProbeError);
                continue;
            }
            if (!string.Equals(NormalizeNativeModel(camera.Model), expectedModel, StringComparison.Ordinal))
            {
                continue;
            }

            var opened = false;
            var identityRead = false;
            var serialMatches = false;
            var closed = false;
            try
            {
                native.OpenCamera(camera.CameraId);
                opened = true;
                serialMatches = native.GetSerialNumber(camera.CameraId).AsSpan().SequenceEqual(expectedSerial);
                identityRead = true;
            }
            catch (AsiException ex)
            {
                RecordSelectionProbeError(ex.ErrorCode, ref nonDisconnectProbeError, ref disconnectProbeError);
                // Inventory entries that cannot safely identify themselves are not selection candidates.
            }
            finally
            {
                if (opened)
                {
                    try
                    {
                        native.CloseCamera(camera.CameraId);
                        closed = true;
                    }
                    catch (AsiException ex)
                    {
                        RecordSelectionProbeError(ex.ErrorCode, ref nonDisconnectProbeError, ref disconnectProbeError);
                        // An entry that cannot close cleanly is not safe to select.
                    }
                }
            }

            if (identityRead && closed && serialMatches)
            {
                matches.Add(camera);
            }
        }

        if (matches.Count == 0)
        {
            if (nonDisconnectProbeError is { } nonDisconnectError)
            {
                throw CreateInitializationException(nonDisconnectError);
            }
            if (disconnectProbeError is { } disconnectError)
            {
                throw CreateInitializationException(disconnectError);
            }
            throw new InvalidOperationException("The configured ASI camera is not connected.");
        }
        if (matches.Count > 1)
        {
            throw new InvalidOperationException("The configured ASI camera identity is ambiguous.");
        }
        if (!string.Equals(NormalizeNativeModel(matches[0].Model), expectedModel, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The selected ASI camera does not match the configured expected model.");
        }
        return matches[0];
    }

    private static void RecordSelectionProbeError(
        AsiErrorCode errorCode,
        ref AsiErrorCode? nonDisconnectProbeError,
        ref AsiErrorCode? disconnectProbeError)
    {
        if (AsiException.IsDisconnectError(errorCode))
        {
            disconnectProbeError ??= errorCode;
        }
        else
        {
            nonDisconnectProbeError ??= errorCode;
        }
    }

    private static InvalidOperationException CreateInitializationException(AsiErrorCode errorCode)
    {
        var isDisconnected = AsiException.IsDisconnectError(errorCode);
        var exception = isDisconnected
            ? new InvalidOperationException(
                $"The configured ASI camera is not connected or accessible (ASI error {(int)errorCode}: {errorCode}).")
            : new InvalidOperationException(
                $"The configured ASI camera failed initialization with ASI error {(int)errorCode} ({errorCode}).");
        exception.Data["AsiErrorCode"] = errorCode.ToString();
        exception.Data["IsCameraDisconnected"] = isDisconnected;
        return exception;
    }

    private static void ValidateCameraAndControls(
        CameraModuleConfig configuration,
        ZwoAsiCameraModuleOptions options,
        AsiCameraInfo camera,
        ResolvedSensorReadout readout,
        Dictionary<AsiControlType, AsiControlCaps> controls)
    {
        if (!string.Equals(NormalizeNativeModel(camera.Model), options.ExpectedModel, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The selected ASI camera does not match the validated physical profile.");
        }
        var sensor = configuration.Rig.Sensor;
        if (camera.MaximumWidth != sensor.WidthPixels || camera.MaximumHeight != sensor.HeightPixels ||
            Math.Abs(camera.PixelSizeMicrons - sensor.PixelSizeMicrons) > 0.0001 ||
            camera.BitDepth != readout.Profile.SampleDepthBits)
        {
            throw new InvalidOperationException("The selected ASI camera geometry or ADC depth does not match the configured rig.");
        }
        if (camera.IsColorCamera != (sensor.ColorMode == SensorColorMode.Color) ||
            camera.IsColorCamera && (camera.BayerPattern != AsiBayerPattern.Rg ||
                readout.Layout.CfaPattern != ColorFilterArrayPattern.Rggb))
        {
            throw new InvalidOperationException("The selected ASI camera color/CFA layout does not match the configured rig.");
        }
        if (!camera.SupportedBins.Contains(readout.Profile.BinX) || !camera.SupportedImageTypes.Contains(AsiImageType.Raw16))
        {
            throw new NotSupportedException("The selected ASI camera does not advertise the configured bin and RAW16 mode.");
        }
        foreach (var required in new[]
                 {
                     AsiControlType.Exposure, AsiControlType.Gain, AsiControlType.Offset,
                     AsiControlType.BandwidthOverload
                 })
        {
            if (!controls.TryGetValue(required, out var capability) || !capability.IsWritable)
            {
                throw new NotSupportedException($"The selected ASI camera lacks required writable control {required}.");
            }
        }
        ValidateControlRange(controls[AsiControlType.Offset], options.Offset);
        ValidateControlRange(controls[AsiControlType.BandwidthOverload], options.UsbBandwidth);
        ValidateConfiguredSetpoints(configuration.Rig.Pipeline, controls);
    }

    private DateTimeOffset ApplySetpointCore(CaptureSetpoint setpoint, CancellationToken cancellationToken)
    {
        if (setpoint.Exposure <= TimeSpan.Zero || !double.IsFinite(setpoint.Gain) ||
            setpoint.Gain < 0 || setpoint.Gain != Math.Truncate(setpoint.Gain) ||
            setpoint.TargetFps is { } fps && (!double.IsFinite(fps) || fps <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(setpoint), "ASI exposure and gain setpoints must be positive finite values in native control units.");
        }
        var exposureMicroseconds = ToExposureMicroseconds(setpoint.Exposure, nameof(setpoint));
        var gain = ToGain(setpoint.Gain, nameof(setpoint));
        var exposureCaps = GetWritableControl(AsiControlType.Exposure);
        var gainCaps = GetWritableControl(AsiControlType.Gain);
        ValidateControlRange(exposureCaps, exposureMicroseconds);
        ValidateControlRange(gainCaps, gain);

        cancellationToken.ThrowIfCancellationRequested();
        _native!.SetControlValue(_cameraId, AsiControlType.Exposure, exposureMicroseconds, automatic: false);
        var actualExposure = _native.GetControlValue(_cameraId, AsiControlType.Exposure);
        cancellationToken.ThrowIfCancellationRequested();
        _native.SetControlValue(_cameraId, AsiControlType.Gain, gain, automatic: false);
        var actualGain = _native.GetControlValue(_cameraId, AsiControlType.Gain);
        if (actualExposure.Automatic || actualGain.Automatic)
        {
            throw new InvalidOperationException("The ASI camera retained automatic exposure or gain after a manual setpoint.");
        }
        ValidateControlRange(exposureCaps, actualExposure.Value);
        ValidateControlRange(gainCaps, actualGain.Value);
        _effectiveExposure = TimeSpan.FromTicks(checked(actualExposure.Value * 10));
        _effectiveGain = actualGain.Value;
        _setpointAppliedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        return _setpointAppliedUtc.Value;
    }

    private void SetAndRequireReadback(AsiControlType type, long value)
    {
        var caps = GetWritableControl(type);
        ValidateControlRange(caps, value);
        _native!.SetControlValue(_cameraId, type, value, automatic: false);
        var actual = _native.GetControlValue(_cameraId, type);
        if (actual.Automatic || actual.Value != value)
        {
            throw new InvalidOperationException($"ASI control {type} did not retain the configured manual value.");
        }
        if (type == AsiControlType.Offset)
        {
            _effectiveOffset = actual.Value;
        }
    }

    private void SetOptionalBooleanControl(AsiControlType type, bool enabled)
    {
        if (_controls!.TryGetValue(type, out var caps) && caps.IsWritable)
        {
            SetAndRequireReadback(type, enabled ? 1 : 0);
        }
        else if (enabled)
        {
            throw new NotSupportedException($"The selected ASI camera lacks required control {type}.");
        }
    }

    private void ValidateRoiReadback(ResolvedSensorReadout readout)
    {
        var roi = _native!.GetRoiFormat(_cameraId);
        var position = _native.GetStartPosition(_cameraId);
        if (roi.Width != readout.Layout.Width || roi.Height != readout.Layout.Height ||
            roi.Bin != readout.Profile.BinX || roi.ImageType != AsiImageType.Raw16 ||
            position.X != readout.Profile.Roi.X / readout.Profile.BinX ||
            position.Y != readout.Profile.Roi.Y / readout.Profile.BinY)
        {
            throw new InvalidOperationException("The ASI camera did not retain the configured ROI, bin, format, or start position.");
        }
    }

    private double ReadTemperature()
    {
        if (_controls!.ContainsKey(AsiControlType.Temperature))
        {
            var temperature = _native!.GetControlValue(_cameraId, AsiControlType.Temperature);
            return temperature.Value / 10d;
        }
        return double.NaN;
    }

    private AsiControlCaps GetWritableControl(AsiControlType type)
    {
        if (_controls is null || !_controls.TryGetValue(type, out var caps) || !caps.IsWritable)
        {
            throw new NotSupportedException($"The selected ASI camera lacks required writable control {type}.");
        }
        return caps;
    }

    private static void ValidateControlRange(AsiControlCaps caps, long value)
    {
        if (value < caps.Minimum || value > caps.Maximum)
        {
            throw new ArgumentOutOfRangeException(nameof(value), $"ASI control {caps.Type} is outside the camera capability range.");
        }
    }

    private void StopActiveExposure()
    {
        if (!_exposureActive || _native is null || !_cameraOpen)
        {
            return;
        }
        _native.StopExposure(_cameraId);
        _exposureActive = false;
    }

    private void AbortActiveExposureAfterFailure()
    {
        try
        {
            StopActiveExposure();
        }
        catch
        {
            CleanupNative(skipExposureStop: true);
        }
    }

    private void CleanupNative(bool skipExposureStop = false, bool throwCloseFailure = false)
    {
        var native = _native;
        if (native is null)
        {
            ResetState();
            return;
        }
        if (!skipExposureStop)
        {
            try
            {
                StopActiveExposure();
            }
            catch
            {
                // Closing and unloading are still required after a failed stop.
            }
        }
        Exception? closeException = null;
        try
        {
            if (_cameraOpen)
            {
                native.CloseCamera(_cameraId);
                _cameraOpen = false;
            }
        }
        catch (Exception exception)
        {
            // Native disposal and managed reset remain best-effort and idempotent.
            closeException = exception;
        }
        try
        {
            native.Dispose();
        }
        catch
        {
            // The managed session must still be invalidated if unloading fails.
        }
        finally
        {
            ResetState();
        }
        if (throwCloseFailure && closeException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(closeException).Throw();
        }
    }

    private void ResetState()
    {
        _native = null;
        _configuration = null;
        _options = null;
        _camera = null;
        _controls = null;
        _readout = null;
        _cameraId = -1;
        _cameraOpen = false;
        _exposureActive = false;
        _effectiveExposure = default;
        _effectiveGain = default;
        _effectiveOffset = default;
        _setpointAppliedUtc = null;
    }

    private void EnsureInitialized()
    {
        ThrowIfDisposed();
        if (_native is null || !_cameraOpen || _configuration is null)
        {
            throw new InvalidOperationException("The ZWO ASI module has not been initialized.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static TimeSpan AddChecked(TimeSpan left, TimeSpan right)
        => TimeSpan.FromTicks(checked(left.Ticks + right.Ticks));

    private static bool TryParseSerial(string value, out byte[] serial)
    {
        serial = Array.Empty<byte>();
        if (value.Length != 16)
        {
            return false;
        }
        try
        {
            serial = Convert.FromHexString(value);
            return serial.Length == 8;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private ResolvedRuntimeConfiguration ResolveRuntimeConfiguration(ZwoAsiCameraModuleOptions options)
    {
        string? libraryPath;
        string? cameraSerial;
        try
        {
            libraryPath = _environmentVariableResolver(options.LibraryPathEnvironmentVariable);
            cameraSerial = _environmentVariableResolver(options.CameraSerialEnvironmentVariable);
        }
        catch
        {
            throw new InvalidOperationException("The configured ASI runtime environment could not be resolved.");
        }
        if (string.IsNullOrWhiteSpace(libraryPath) || !Path.IsPathFullyQualified(libraryPath))
        {
            throw new InvalidOperationException("The configured ASI SDK library environment variable must contain an absolute path.");
        }
        if (cameraSerial is null || !TryParseSerial(cameraSerial, out var serial))
        {
            throw new InvalidOperationException("The configured ASI camera serial environment variable must contain exactly 16 hexadecimal characters.");
        }
        return new ResolvedRuntimeConfiguration(libraryPath, serial);
    }

    private static void ValidateConfiguredSetpoints(
        PipelineExposureProfile pipeline,
        Dictionary<AsiControlType, AsiControlCaps> controls)
    {
        var exposure = controls[AsiControlType.Exposure];
        var gain = controls[AsiControlType.Gain];
        ValidateConfiguredSetpoint(pipeline.DayExposure, pipeline.DayGain, exposure, gain);
        ValidateConfiguredSetpoint(pipeline.NightExposure, pipeline.NightGain, exposure, gain);
        if (pipeline.Envelope is not { } envelope)
        {
            return;
        }

        ValidateConfiguredSetpoint(envelope.MinExposure, envelope.MinGain, exposure, gain);
        ValidateConfiguredSetpoint(envelope.MaxExposure, envelope.MaxGain, exposure, gain);
        ValidateConfiguredSetpoint(envelope.DayDefaults.Exposure, envelope.DayDefaults.Gain, exposure, gain);
        ValidateConfiguredSetpoint(envelope.NightDefaults.Exposure, envelope.NightDefaults.Gain, exposure, gain);
        if (envelope.TwilightDefaults is { } twilight)
        {
            ValidateConfiguredSetpoint(twilight.Exposure, twilight.Gain, exposure, gain);
        }
    }

    private static void ValidateConfiguredSetpoint(
        TimeSpan exposure,
        double gain,
        AsiControlCaps exposureCaps,
        AsiControlCaps gainCaps)
    {
        ValidateControlRange(exposureCaps, ToExposureMicroseconds(exposure, nameof(exposure)));
        ValidateControlRange(gainCaps, ToGain(gain, nameof(gain)));
    }

    private static long ToExposureMicroseconds(TimeSpan exposure, string parameterName)
    {
        var microseconds = exposure.TotalMicroseconds;
        if (exposure <= TimeSpan.Zero || !double.IsFinite(microseconds) || microseconds > long.MaxValue)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
        var rounded = checked((long)Math.Round(microseconds, MidpointRounding.AwayFromZero));
        return rounded > 0 ? rounded : throw new ArgumentOutOfRangeException(parameterName);
    }

    private static long ToGain(double gain, string parameterName)
    {
        if (!double.IsFinite(gain) || gain < 0 || gain != Math.Truncate(gain) || gain > long.MaxValue)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
        return checked((long)gain);
    }

    private static bool IsValidEnvironmentVariableName(string value)
        => !string.IsNullOrWhiteSpace(value) &&
            !value.Contains('=', StringComparison.Ordinal) &&
            !value.Contains('\0', StringComparison.Ordinal);

    private static string NormalizeNativeModel(string value)
        => value.StartsWith("ZWO ", StringComparison.Ordinal) ? value[4..] : value;

    private sealed record ValidatedConfiguration(
        ZwoAsiCameraModuleOptions Options,
        ResolvedSensorReadout Readout);

    private sealed record ResolvedRuntimeConfiguration(string LibraryPath, byte[] Serial);
}
