"""Observe successful operations only in the disposable source export."""
from pathlib import Path
from shutil import copyfile


def instrument(root: Path) -> None:
    core = root / "src/HVO.SkyMonitor.AgentCore"
    common = root / "src/HVO.SkyMonitor.CameraAgent.Common"
    processing = root / "src/HVO.SkyMonitor.Processing"
    tests = root / "tests/HVO.SkyMonitor.CameraAgent.Tests"
    here = Path(__file__).parent
    copyfile(here / "Probe.cs", core / "RollingProbe.cs")
    copyfile(here / "RollingEvidence.cs", tests / "RollingEvidence.cs")

    def edit(path, anchor, replacement):
        source = path.read_text()
        if source.count(anchor) != 1:
            raise ValueError(f"Expected one {anchor!r} in {path}. Recheck attribution.")
        path.write_text(source.replace(anchor, replacement))

    def after(path, anchor, statement):
        edit(path, anchor, anchor + "\n" + statement)

    def time(path, name, start, stop):
        edit(path, start, f"var {name}Start = RollingProbe.Start();\n" + start)
        after(path, stop, f'RollingProbe.Current.End("{name}", {name}Start);')

    # Measure the real reader, without issuing a second SELECT or changing its horizon.
    selector = common / "Capture/Processing/ProcessingRawWindowSelector.cs"
    edit(selector, "var maximumCount =", "var selectStart = RollingProbe.Start(); var maximumCount =")
    edit(selector, "return selected;", 'RollingProbe.Current.Selected = selected.Length; RollingProbe.Current.End("select", selectStart); return selected;')
    edit(selector, "using (var reader =", "var readStart = RollingProbe.Start(); using (var reader =")
    edit(selector, "candidates.Add((", "RollingProbe.Current.Queried++; candidates.Add((")
    after(selector, "reader.GetString(6)));", "RollingProbe.Current.Materialized++; RollingProbe.Current.ManifestBytes += candidates[^1].ManifestJson.Length;")
    edit(selector, "var compatible = new List", 'RollingProbe.Current.End("reader", readStart); var compatible = new List')
    after(selector, "var parsed = CaptureContractJson.ParseManifest(candidate.ManifestJson);", "RollingProbe.Current.Parsed++;")

    ingress = common / "RawIngress/RawCaptureIngress.cs"
    for name, call in [
        ("binding", "binding ??= await PrepareGraphBindingAsync(configuration, submission, cancellationToken)"),
        ("acceptGate", "await _acceptGate.WaitAsync(cancellationToken)"),
        ("lifecycleGateWait", "            await lifecycleGate.WaitAsync(cancellationToken)"),
    ]:
        time(ingress, name, call, call + ".ConfigureAwait(false);")
    after(ingress, "var evidence = entry?.ManifestJson;", "if (evidence is not null) RollingProbe.Current.KeyedHits++;")
    after(ingress, "var payloadSha256 = Convert.ToHexString(SHA256.HashData(frame.PixelData.Span));",
          'RollingProbe.Current.Record("ingress.hash", payloadSha256, frame.PixelData.Length);')
    edit(ingress, "var pendingSilo = _silo is not null && existingCapture.Exists",
         "RollingProbe.Current.RetryChecks++; var pendingSilo = _silo is not null && existingCapture.Exists")
    time(ingress, "refresh", '_logger.RawIngressSqliteSucceeded("commit");',
         "_telemetry.RecordCommit(outcome, frame.PixelData.Length, duration);\n"
         "            await RefreshLaneStateAsync(CancellationToken.None).ConfigureAwait(false);")
    after(ingress, "await _files.PublishPayloadAsync(paths, frame.PixelData, CancellationToken.None).ConfigureAwait(false);",
          'RollingProbe.Current.Record("stage.write", payloadSha256, frame.PixelData.Length);')
    after(common / "RawIngress/RawIngressTelemetry.cs",
          "internal void RecordReconciliation(RawIngressReconciliationSummary summary)\n    {", "HVO.SkyMonitor.AgentCore.RollingProbe.Current.Reconciliations++;")

    # Existing digest values identify the payload. The probes never hash the frame again.
    for path, expression, name in [
        (core / "FrameReconstructor.cs", "payload", "reconstruct"),
        (processing / "ProcessingIdentity.cs", "payload.Span", "processing"),
    ]:
        digest = f"Convert.ToHexString(SHA256.HashData({expression}))"
        edit(path, digest, f'RollingProbe.Current.Record("{name}.hash", {digest}, payload.Length)')

    for path in [common / "Silo/SiloObjectStore.cs", common / "Silo/SiloFilePayloadSpool.cs",
                 tests / "Silo/SiloTestStore.cs"]:
        edit(path, "using System.Security.Cryptography;", "using System.Security.Cryptography;\n"
             "using RollingProbe = HVO.SkyMonitor.AgentCore.RollingProbe;")
    after(common / "Silo/SiloFilePayloadSpool.cs", "await CopyVerifiedAsync(input, output, member, ct).ConfigureAwait(false);",
          'RollingProbe.Current.Record("spool.hash", member.Sha256, member.Length); RollingProbe.Current.Record("spool.write", member.Sha256, member.Length);')
    edit(common / "Silo/SiloObjectStore.cs", "return new(mismatch is null ? SiloProbeStatus.Verified",
         'if (mismatch is null) { RollingProbe.Current.Record("silo.get", expectedSha256, length, destination: bytes is not null); '
         'RollingProbe.Current.Record("silo.hash", expectedSha256, length); }\nreturn new(mismatch is null ? SiloProbeStatus.Verified')
    fixture = tests / "Silo/SiloTestStore.cs"
    # Count actual retained full-size versions, including warmup products. Only
    # digest strings escape this check. The measurement never takes ownership.
    edit(fixture, "public long BytesStored", """
    internal string[] FrameVersions(int length)
    {
        lock (_gate)
            return _objects.Values.SelectMany(static versions => versions)
                .Where(version => version.Bytes.Length == length)
                .Select(static version => version.Metadata[SiloObjectHeaders.Sha256].ToUpperInvariant()).ToArray();
    }

    public long BytesStored""")
    after(fixture, "bytes = buffer.ToArray();",
          'RollingProbe.Current.Record("fixture.put", request.Sha256, bytes.Length, capacity: buffer.Capacity); '
          'RollingProbe.Current.Record("fixture.buffer.copy", request.Sha256, bytes.Length); '
          'RollingProbe.Current.Record("fixture.array.copy", request.Sha256, bytes.Length);')
    edit(fixture, "SiloHash.Sha256(bytes), request.Sha256",
         'RollingProbe.Current.Record("fixture.hash", SiloHash.Sha256(bytes), bytes.Length), request.Sha256')
    after(fixture, "var found = versions.FirstOrDefault(stored => stored.VersionId == versionId);",
          'if (found is not null && found.Metadata.TryGetValue(SiloObjectHeaders.Sha256, out var digest)) '
          'RollingProbe.Current.Record("fixture.get.copy", digest, found.Bytes.Length);')

    worker = common / "Capture/FrameProcessingWorker.cs"
    edit(worker, "var payload = (replay", 'RollingProbe.Current.Stage = "primary"; var payload = (replay')
    frozen = common / "Capture/Processing/CaptureProcessingPersistence.cs"
    edit(frozen, "var payload = await storage.ReadRawAsync(entry.Descriptor, cancellationToken)",
         'RollingProbe.Current.Stage = "frozen"; var frozenStart = RollingProbe.Start();\n'
         'var payload = await storage.ReadRawAsync(entry.Descriptor, cancellationToken)')
    edit(frozen, "artifacts.Add(new ProcessingArtifact(\n                entry.Descriptor.Artifact.ArtifactId,",
         'RollingProbe.Current.End("frozen-" + entry.Descriptor.Artifact.ArtifactId.ToString("N"), frozenStart);\n'
         'artifacts.Add(new ProcessingArtifact(\n                entry.Descriptor.Artifact.ArtifactId,')
    after(common / "Capture/Processing/RollingCombinationCaptureProcessingStep.cs",
          "Payload = sourceArtifact.Frame.PixelData.ToArray()\n        };",
          'RollingProbe.Current.Stage = "mean"; RollingProbe.Current.Record("rolling.copy", context.ReconstructionDescriptor!.Artifact.ChecksumSha256, current.Payload.Length);')
    edit(frozen, "await Silo.PublishProcessingAsync(identity,", 'RollingProbe.Current.Stage = "publish"; await Silo.PublishProcessingAsync(identity,')
