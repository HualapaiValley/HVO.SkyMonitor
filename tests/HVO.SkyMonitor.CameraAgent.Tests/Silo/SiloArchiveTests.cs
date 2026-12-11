using System.Net;
using System.Security.Cryptography.X509Certificates;
using Amazon.S3;
using Amazon.S3.Model;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloArchiveTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void ArchiveTransportRetiresPooledConnectionsForDnsRefresh()
    {
        using var handler = SiloArchiveTransport.CreateHandler(new X509ChainPolicy());
        Assert.IsTrue(handler.PooledConnectionLifetime >= TimeSpan.FromMinutes(2));
        Assert.IsTrue(handler.PooledConnectionLifetime <= TimeSpan.FromMinutes(5));
    }

    [TestMethod]
    public async Task CompletingImmediateProfileFailureDoesNotResumeJoinedReaderInline()
    {
        var token = CancellationToken.None;
        var marker = new SiloArchiveMarker(SiloArchiveStore.MarkerFormat, SiloArchiveFixture.StoreId, SiloArchiveFixture.Bucket,
            new string('a', 64), SiloArchiveStore.RetentionPolicy);
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        using var store = new SiloArchiveStore(client.Object, marker, TimeProvider.System, Mock.Of<IDisposable>());
        var ownerThread = Environment.CurrentManagedThreadId;
        var startingOwner = true;
        Task? joinedReader = null;
        Task<bool>? resumedInline = null;
        client.Setup(s3 => s3.GetBucketVersioningAsync(It.IsAny<GetBucketVersioningRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                // Join the published check before the initiating reader publishes its already-completed S3 task.
                joinedReader = store.VerifyReadProfileAsync(token).AsTask();
                resumedInline = joinedReader.ContinueWith(_ => Environment.CurrentManagedThreadId == ownerThread && startingOwner,
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return Task.FromException<GetBucketVersioningResponse>(new AmazonS3Exception("Fixture refused credentials.")
                {
                    StatusCode = HttpStatusCode.Forbidden
                });
            });
        client.Setup(s3 => s3.Dispose());

        var owner = store.VerifyReadProfileAsync(token).AsTask();
        startingOwner = false;

        Assert.IsNotNull(joinedReader);
        Assert.IsNotNull(resumedInline);
        var ownerFailure = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => owner).ConfigureAwait(false);
        var joinedFailure = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => joinedReader).ConfigureAwait(false);
        Assert.AreEqual("archive-credentials-refused", ownerFailure.Reason);
        Assert.AreEqual(ownerFailure.Reason, joinedFailure.Reason);
        Assert.IsFalse(await resumedInline.ConfigureAwait(false));
    }

    [TestMethod]
    public async Task RestoreReadersShareOneProfileCheckUntilInvalidationExpiryOrReconfiguration()
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var fixtureLifetime = fixture.ConfigureAwait(false);
        var clock = new FakeTimeProvider(SiloHarness.Start);
        var checks = 0;
        fixture.BeforeProfileCheckAsync = _ =>
        {
            Interlocked.Increment(ref checks);
            return Task.CompletedTask;
        };
        using var pool = new SiloArchiveReadPool(clock);
        var connection = SiloArchiveStore.ReadConnection(fixture.Settings, fixture.Marker);
        using var first = pool.Rent(connection);
        using var second = pool.Rent(connection);
        Assert.AreSame(first.Store, second.Store);
        await Task.WhenAll(first.Store.VerifyReadProfileAsync(token).AsTask(),
            second.Store.VerifyReadProfileAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1, checks);

        first.Store.InvalidateReadProfile();
        fixture.UnavailableKey = SiloArchiveStore.MarkerKey;
        await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => second.Store.VerifyReadProfileAsync(token).AsTask()).ConfigureAwait(false);
        fixture.UnavailableKey = null;
        await first.Store.VerifyReadProfileAsync(token).ConfigureAwait(false);
        Assert.AreEqual(3, checks);

        clock.Advance(TimeSpan.FromSeconds(31));
        await second.Store.VerifyReadProfileAsync(token).ConfigureAwait(false);
        using var replacement = pool.Rent(connection with { AccessKey = "ReplacementReader" });
        Assert.AreNotSame(first.Store, replacement.Store);
        await replacement.Store.VerifyReadProfileAsync(token).ConfigureAwait(false);
        await first.Store.VerifyReadProfileAsync(token).ConfigureAwait(false);
        Assert.AreEqual(5, checks);
    }

    [TestMethod]
    public async Task InvalidatingInFlightProfileRequiresFreshVerificationBeforeAnyReaderSucceeds()
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var fixtureLifetime = fixture.ConfigureAwait(false);
        using var store = SiloArchiveStore.Create(fixture.Settings, new FakeTimeProvider(SiloHarness.Start));
        var oldCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOldCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFreshCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        fixture.BeforeProfileCheckAsync = requestToken => Interlocked.Increment(ref checks) switch
        {
            1 => SignalAndWaitAsync(oldCheckStarted, finishOldCheck, requestToken),
            2 => SignalAndWaitAsync(freshCheckStarted, finishFreshCheck, requestToken),
            _ => Task.CompletedTask
        };

        var first = store.VerifyReadProfileAsync(token).AsTask();
        try
        {
            await oldCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            var joinedOldCheck = store.VerifyReadProfileAsync(token).AsTask();
            store.InvalidateReadProfile();
            finishOldCheck.SetResult();

            // Only the original readers can launch the fresh check, after the stale success.
            await freshCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            var joinedFreshCheck = store.VerifyReadProfileAsync(token).AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(joinedOldCheck.IsCompleted);
            Assert.IsFalse(joinedFreshCheck.IsCompleted);
            finishFreshCheck.SetResult();
            await Task.WhenAll(first, joinedOldCheck, joinedFreshCheck).WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            await store.VerifyReadProfileAsync(token).ConfigureAwait(false);
            Assert.AreEqual(2, checks);
        }
        finally
        {
            finishOldCheck.TrySetResult();
            finishFreshCheck.TrySetResult();
        }

        static Task SignalAndWaitAsync(TaskCompletionSource entered, TaskCompletionSource resume, CancellationToken cancellationToken)
        {
            entered.SetResult();
            return resume.Task.WaitAsync(cancellationToken);
        }
    }

    [TestMethod]
    public async Task ConcurrentRestoreReadersShareOneUnreachableCheckAndRecoverImmediately()
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var fixtureLifetime = fixture.ConfigureAwait(false);
        using var store = SiloArchiveStore.Create(fixture.Settings, new FakeTimeProvider(SiloHarness.Start));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        fixture.BeforeProfileCheckAsync = async requestToken =>
        {
            Interlocked.Increment(ref checks);
            entered.TrySetResult();
            await resume.Task.WaitAsync(requestToken).ConfigureAwait(false);
        };
        fixture.DisconnectKey = SiloArchiveStore.MarkerKey;

        var first = store.VerifyReadProfileAsync(token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        var waiting = Enumerable.Range(1, SiloArchiveWorker.RestoreReadLimit - 1)
            .Select(_ => store.VerifyReadProfileAsync(token).AsTask()).ToArray();
        resume.SetResult();
        foreach (var reader in waiting.Prepend(first))
        {
            var failure = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => reader).ConfigureAwait(false);
            Assert.AreEqual(SiloArchiveStore.UnreachableReason, failure.Reason);
        }
        Assert.AreEqual(1, checks);

        fixture.DisconnectKey = null;
        await store.VerifyReadProfileAsync(token).ConfigureAwait(false);
        Assert.AreEqual(2, checks);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancelingOneProfileReaderLeavesTheOtherReaderAbleToVerify(bool cancelOwner)
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var fixtureLifetime = fixture.ConfigureAwait(false);
        using var store = SiloArchiveStore.Create(fixture.Settings, TimeProvider.System);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        fixture.BeforeProfileCheckAsync = async requestToken =>
        {
            if (Interlocked.Increment(ref checks) != 1) return;
            entered.SetResult();
            await resume.Task.WaitAsync(requestToken).ConfigureAwait(false);
        };

        var first = store.VerifyReadProfileAsync(cancelOwner ? canceled.Token : token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        var second = store.VerifyReadProfileAsync(cancelOwner ? token : canceled.Token).AsTask();
        await canceled.CancelAsync().ConfigureAwait(false);
        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelOwner ? first : second).ConfigureAwait(false);
            if (cancelOwner)
                await second.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        finally
        {
            resume.SetResult();
        }
        if (!cancelOwner)
            await first.ConfigureAwait(false);
        Assert.AreEqual(cancelOwner ? 2 : 1, checks);
    }

    [TestMethod]
    [DataRow("Endpoint", "http://127.0.0.1")]
    [DataRow("Endpoint", "https://127.0.0.1/path")]
    [DataRow("AccessKey", "reader/key")]
    [DataRow("SecretKey", "secret with spaces")]
    [DataRow("Bucket", "Archive_Bucket")]
    [DataRow("Bucket", "two..dots")]
    [DataRow("AuthorityPem", "invalid certificate")]
    public async Task StoreRefusesInvalidArchiveConfiguration(string field, string value)
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        fixture.Settings[field] = value;
        Assert.ThrowsExactly<ArgumentException>(() => SiloArchiveStore.Create(fixture.Settings, TimeProvider.System).Dispose());
    }

    [TestMethod]
    [DataRow("untrusted")]
    [DataRow("expired")]
    [DataRow("wrong-host")]
    [DataRow("no-eku")]
    public async Task StoreClassifiesTlsFailuresInProfileExactProbeJournalAndRetention(string profile)
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token, profile).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        using var store = SiloArchiveStore.Create(fixture.Settings, TimeProvider.System);
        var locator = new SiloExactLocator(store.Marker.StoreId, store.Marker.Bucket, "p/payload", "version-1");
        var identity = new SiloObjectIdentity(SiloIdentityKind.Member, "artifact", "1", new string('b', 64), 1);
        var commit = new SiloCommittedSegment(new(1, 1), new string('c', 64), "journal-version");
        var verify = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => store.VerifyAsync(token).AsTask()).ConfigureAwait(false);
        var retain = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() =>
            store.ReadRetentionAsync(locator, token).AsTask()).ConfigureAwait(false);
        var probe = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() =>
            store.ProbeAsync(identity, locator, captureBytes: false, token).AsTask()).ConfigureAwait(false);
        var journal = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => store.ReadSegmentAsync(commit, token).AsTask()).ConfigureAwait(false);
        foreach (var failure in new[] { verify, retain, probe, journal })
        {
            Assert.AreEqual("failed", failure.State);
            Assert.AreEqual("archive-tls-failed", failure.Reason);
            Assert.AreEqual(failure.Reason, failure.Message);
            Assert.IsNull(failure.InnerException);
        }
    }

    [TestMethod]
    public async Task RetentionRequiresADateWhenModeIsSetAndTreatsUnspecifiedDatesAsUtc()
    {
        var token = TestContext.CancellationToken;
        var marker = new SiloArchiveMarker(SiloArchiveStore.MarkerFormat, SiloArchiveFixture.StoreId, SiloArchiveFixture.Bucket,
            new string('b', 64), SiloArchiveStore.RetentionPolicy);
        var locator = new SiloExactLocator(marker.StoreId, marker.Bucket, "p/payload", "version-1");
        var unspecified = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(s3 => s3.Dispose());
        client.SetupSequence(s3 => s3.GetObjectMetadataAsync(It.Is<GetObjectMetadataRequest>(request =>
            request.BucketName == locator.Bucket && request.Key == locator.Key && request.VersionId == locator.VersionId),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetObjectMetadataResponse { VersionId = locator.VersionId, ObjectLockMode = ObjectLockMode.Governance })
            .ReturnsAsync(new GetObjectMetadataResponse
            {
                VersionId = locator.VersionId,
                ObjectLockMode = ObjectLockMode.Governance,
                ObjectLockRetainUntilDate = unspecified,
                ObjectLockLegalHoldStatus = ObjectLockLegalHoldStatus.On
            });
        using var store = new SiloArchiveStore(client.Object, marker, TimeProvider.System, Mock.Of<IDisposable>());
        var refused = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() =>
            store.ReadRetentionAsync(locator, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("failed", refused.State);
        Assert.AreEqual("archive-retention-invalid", refused.Reason);
        var retained = await store.ReadRetentionAsync(locator, token).ConfigureAwait(false);
        Assert.IsTrue(retained.LegalHold);
        Assert.AreEqual("GOVERNANCE", retained.Mode);
        Assert.AreEqual(new DateTimeOffset(unspecified, TimeSpan.Zero), retained.RetainUntilUtc);
    }

    [TestMethod]
    public async Task LegalHoldIsIndependentOfFiniteRetentionAndRequiresCustodyCredentialsToPlace()
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var clock = new SiloTestClock(SiloHarness.Start);
        using var store = SiloArchiveStore.Create(fixture.Settings, clock);
        var locator = new SiloExactLocator(store.Marker.StoreId, store.Marker.Bucket, "p/payload", "version-1");
        var otherVersion = locator with { VersionId = "version-2" };
        fixture.Put(locator.Key, locator.VersionId, SiloArchiveFixture.Payload);
        fixture.Put(otherVersion.Key, otherVersion.VersionId, SiloArchiveFixture.Payload);
        var retainUntil = clock.GetUtcNow().AddDays(1);
        fixture.SetRetention(locator, retainUntil);

        var retained = await store.ReadRetentionAsync(locator, token).ConfigureAwait(false);
        Assert.AreEqual(retainUntil, retained.RetainUntilUtc);
        Assert.IsFalse(retained.LegalHold);
        Assert.IsFalse(await store.HasLegalHoldAsync(locator, token).ConfigureAwait(false));
        Assert.IsFalse(await store.TryPlaceLegalHoldAsync(fixture.Settings, locator, token).ConfigureAwait(false));
        Assert.AreEqual(0, fixture.LegalHoldWrites);

        fixture.ConfigureCustodyCredentials();
        Assert.IsTrue(await store.TryPlaceLegalHoldAsync(fixture.Settings, locator, token).ConfigureAwait(false));
        Assert.AreEqual(1, fixture.LegalHoldWrites);
        Assert.IsTrue(await store.HasLegalHoldAsync(locator, token).ConfigureAwait(false));
        Assert.IsFalse(await store.HasLegalHoldAsync(otherVersion, token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ExpiryAcceptsMaintenanceClockSkewButRefusesATamperedVersion()
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var clock = new SiloTestClock(SiloHarness.Start);
        using var store = SiloArchiveStore.Create(fixture.Settings, clock);
        var locator = new SiloExactLocator(store.Marker.StoreId, store.Marker.Bucket, "p/full/payload", "version-1");
        Assert.IsFalse(await store.WasExpiredAsync(locator, token).ConfigureAwait(false));
        fixture.WriteExpiry(locator, clock.GetUtcNow().AddMilliseconds(1));
        Assert.IsTrue(await store.WasExpiredAsync(locator, token).ConfigureAwait(false));
        fixture.WriteExpiry(locator, clock.GetUtcNow(), tampered: true);
        var refused = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() =>
            store.WasExpiredAsync(locator, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("failed", refused.State);
        Assert.AreEqual("archive-expiry-disposition-invalid", refused.Reason);
    }

    [TestMethod]
    public async Task StoreVerificationDistinguishesMismatchUnreachableAndCancellation()
    {
        var token = TestContext.CancellationToken;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        using var store = SiloArchiveStore.Create(fixture.Settings, TimeProvider.System);
        await store.VerifyAsync(token).ConfigureAwait(false);

        fixture.Put(SiloArchiveStore.MarkerKey, SiloArchiveFixture.MarkerVersion,
            SiloJson.Serialize(fixture.Marker with { SourceBindingId = new string('b', 64) }));
        var mismatch = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => store.VerifyAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("archive-binding-mismatch", mismatch.Reason);
        Assert.AreEqual("blocked", mismatch.State);
        fixture.Put(SiloArchiveStore.MarkerKey, SiloArchiveFixture.MarkerVersion, "{"u8.ToArray());
        var badJson = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => store.VerifyAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("archive-marker-invalid", badJson.Reason);
        Assert.AreEqual("failed", badJson.State);
        fixture.UnavailableKey = SiloArchiveStore.MarkerKey;
        var outage = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() => store.VerifyAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("archive-unreachable", outage.Reason);
        Assert.AreEqual("blocked", outage.State);

        fixture.StallKey = SiloArchiveStore.MarkerKey;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var verifying = store.VerifyAsync(cancel.Token).AsTask();
        await fixture.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => verifying).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("manifest", "archive-version-digest-mismatch")]
    [DataRow("payload", "archive-version-digest-mismatch")]
    [DataRow("receipt", "archive-journal-digest-mismatch")]
    public async Task ReceiptRechecksManifestPayloadAndJournalBytes(string corrupt, string reason)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(silo.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        var (reference, source, published) = await PublishAndReplicateAsync(silo, fixture, draft, token).ConfigureAwait(false);
        using var archive = SiloArchiveStore.Create(fixture.Settings, silo.Clock);
        var verification = new SiloArchiveVerification(archive, silo.Clock);
        var records = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
        var receipt = await silo.AppendAsync([.. records.Records]).ConfigureAwait(false);
        fixture.Replicate(silo.Local, receipt);
        var copies = await verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).ConfigureAwait(false);
        Assert.HasCount(published.Members.Count + 1, copies.Copies);

        var locator = corrupt switch
        {
            "manifest" => published.Manifest.Locator,
            "receipt" => archive.SegmentLocator(receipt),
            _ => published.Members[0].Locator
        };
        var original = silo.Local.Read(locator.Key, locator.VersionId);
        original[0] ^= 0x80;
        fixture.Put(locator.Key, locator.VersionId, original);
        var invalid = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() =>
            verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("failed", invalid.State);
        Assert.AreEqual(reason, invalid.Reason);
    }

    [TestMethod]
    public async Task MissingOptionalPublicationMemberDoesNotPreventAValidReceipt()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(silo.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var (reference, source, publish) = await PublishAndReplicateAsync(silo, fixture, SiloDrafts.Capture(silo.Payloads, 1, rawRequired: false),
            token, requiredOnly: true).ConfigureAwait(false);
        using var archive = SiloArchiveStore.Create(fixture.Settings, silo.Clock);
        var verification = new SiloArchiveVerification(archive, silo.Clock);

        var records = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
        var receipt = await silo.AppendAsync([.. records.Records]).ConfigureAwait(false);
        fixture.Replicate(silo.Local, receipt);
        var evidence = await verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).ConfigureAwait(false);

        Assert.HasCount(2, evidence.Copies);
        Assert.IsTrue(evidence.Copies.Any(copy => copy.Identity.Id == publish.Members.Single(member => member.Required).ArtifactId));
        Assert.IsFalse(evidence.Copies.Any(copy => copy.Identity.Id == publish.Members.Single(member => !member.Required).ArtifactId));
    }

    [TestMethod]
    public async Task ManifestAndRequiredExpiryStillExposeDirectOptionalCopyOnAReplacement()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(silo.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var (_, _, dependency) = await PublishAndReplicateAsync(silo, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        var parent = dependency.Members[0];
        var draft = SiloDrafts.Capture(silo.Payloads, 2, rawRequired: false) with
        {
            Dependencies = [new(parent.ArtifactId, parent.ArtifactRevision, parent.Sha256, SiloDependencyKind.Compute, true)]
        };
        var (reference, source, publish) = await PublishAndReplicateAsync(silo, fixture, draft, token).ConfigureAwait(false);
        var required = publish.Members.Single(static member => member.Required);
        var removed = new[]
        {
            (new SiloObjectIdentity(SiloIdentityKind.Manifest, publish.GroupId, publish.RevisionId, publish.Manifest.Sha256,
                publish.Manifest.Length), publish.Manifest.Locator),
            (new SiloObjectIdentity(SiloIdentityKind.Member, required.ArtifactId, required.ArtifactRevision,
                required.Sha256, required.Length), required.Locator)
        };
        var now = silo.Clock.GetUtcNow();
        var records = new List<SiloJournalRecord>();
        foreach (var (identity, locator) in removed)
        {
            var id = Guid.NewGuid().ToString("N");
            fixture.Delete(locator);
            silo.Local.Delete(locator);
            records.Add(new SiloExpiryIntentRecord(id, SiloExpiryScope.Role, identity, "test-policy", [new(locator, "local")],
                "age", LastCopy: true));
            records.Add(new SiloExpiryDispositionRecord(id, locator, SiloExpiryOutcome.Deleted, now, "no-such-version"));
            records.Add(new SiloAvailabilityRecord(SiloAvailabilityScope.Role, identity, SiloAvailabilityState.PolicyExpired,
                now, "no-such-version", IntentId: id));
        }
        var through = await silo.AppendAsync([.. records]).ConfigureAwait(false);
        using var archive = SiloArchiveStore.Create(fixture.Settings, silo.Clock);
        var verification = new SiloArchiveVerification(archive, silo.Clock);
        var partial = await verification.VerifyPublicationAsync(reference, source, silo.Index, through.Position, token).ConfigureAwait(false);
        Assert.AreEqual("policy-expired", ((SiloArchiveReceiptRecord)partial.Records[0]).ManifestState);
        var receipt = await silo.AppendAsync([.. partial.Records]).ConfigureAwait(false);
        fixture.Replicate(silo.Local, receipt);
        var replacement = await verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).ConfigureAwait(false);
        Assert.AreEqual(publish.Members.Single(static member => !member.Required).ArtifactId, replacement.Copies.Single().Identity.Id);
        Assert.AreEqual("policy-expired", replacement.Unverified.Single().Value);
        Assert.IsFalse(replacement.Copies.Any(copy => copy.Identity.Id == parent.ArtifactId));
    }

    [TestMethod]
    public async Task UnreachableComputeInputIsRecordedSeparatelyFromVerifiedReopen()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(silo.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var (_, _, input) = await PublishAndReplicateAsync(silo, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        var member = input.Members[0];
        var draft = SiloDrafts.Capture(silo.Payloads, 2) with
        {
            Dependencies = [new(member.ArtifactId, member.ArtifactRevision, member.Sha256, SiloDependencyKind.Compute, Required: true)]
        };
        var (reference, source, _) = await PublishAndReplicateAsync(silo, fixture, draft, token).ConfigureAwait(false);
        using var archive = SiloArchiveStore.Create(fixture.Settings, silo.Clock);
        var verification = new SiloArchiveVerification(archive, silo.Clock);
        var initial = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
        var firstReceipt = await silo.AppendAsync([.. initial.Records]).ConfigureAwait(false);
        fixture.Replicate(silo.Local, firstReceipt);
        fixture.UnavailableKey = member.Locator.Key;

        var previous = await verification.ReadReceiptAsync(firstReceipt, reference, verifyCopies: true, token).ConfigureAwait(false);
        var role = new SiloRoleKey(SiloIdentityKind.Member, member.ArtifactId, member.ArtifactRevision);
        Assert.IsTrue(previous.Copies.Any(copy => copy.Identity.Role == role));
        var records = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
        var receipt = await silo.AppendAsync([.. records.Records]).ConfigureAwait(false);
        fixture.Replicate(silo.Local, receipt);
        var evidence = await verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).ConfigureAwait(false);

        Assert.HasCount(draft.Members.Count + 1, evidence.Copies);
        Assert.AreEqual("blocked", evidence.Unverified[role]);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public async Task DeliberateDependencyExpiryPreservesSurvivingCopies(bool required, bool compute)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(silo.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var (_, _, parent) = await PublishAndReplicateAsync(silo, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        var dependency = parent.Members[0];
        var draft = SiloDrafts.Capture(silo.Payloads, 2) with
        {
            Dependencies = [new(dependency.ArtifactId, dependency.ArtifactRevision, dependency.Sha256, compute ? SiloDependencyKind.Compute : SiloDependencyKind.Reopen, required)]
        };
        var (reference, source, _) = await PublishAndReplicateAsync(silo, fixture, draft, token).ConfigureAwait(false);
        using var archive = SiloArchiveStore.Create(fixture.Settings, silo.Clock);
        var verification = new SiloArchiveVerification(archive, silo.Clock);
        var records = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
        Assert.IsTrue(records.Records.OfType<SiloCopyRecord>().Any(copy => copy.Identity.Id == dependency.ArtifactId));
        var receipt = await silo.AppendAsync([.. records.Records]).ConfigureAwait(false);
        fixture.Replicate(silo.Local, receipt);
        fixture.WriteExpiry(dependency.Locator, silo.Clock.GetUtcNow());

        if (required && !compute)
        {
            var refused = await Assert.ThrowsExactlyAsync<SiloArchiveException>(() =>
                verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).AsTask()).ConfigureAwait(false);
            Assert.AreEqual("archive-copy-policy-expired", refused.Reason);
            var current = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
            var receiptRecord = (SiloArchiveReceiptRecord)current.Records[0];
            Assert.AreEqual("policy-expired", receiptRecord.UnverifiedMembers?.Single().State);
            var partial = await silo.AppendAsync([.. current.Records]).ConfigureAwait(false);
            fixture.Replicate(silo.Local, partial);
            var evidence = await verification.ReadReceiptAsync(partial, reference, verifyCopies: true, token).ConfigureAwait(false);
            Assert.HasCount(draft.Members.Count + 1, evidence.Copies);
            Assert.AreEqual("policy-expired", evidence.Unverified.Single().Value);
        }
        else
        {
            var historic = await verification.ReadReceiptAsync(receipt, reference, verifyCopies: true, token).ConfigureAwait(false);
            Assert.IsTrue(historic.Copies.Any(copy => copy.Identity.Id == dependency.ArtifactId));
            var current = await verification.VerifyPublicationAsync(reference, source, silo.Index, prefix: default, token).ConfigureAwait(false);
            Assert.IsFalse(current.Records.OfType<SiloCopyRecord>().Any(copy => copy.Identity.Id == dependency.ArtifactId));
            var laterReceipt = await silo.AppendAsync([.. current.Records]).ConfigureAwait(false);
            fixture.Replicate(silo.Local, laterReceipt);
            Assert.HasCount(draft.Members.Count + 1, (await verification.ReadReceiptAsync(laterReceipt, reference, verifyCopies: true, token)
                .ConfigureAwait(false)).Copies);
        }
    }

    internal static async Task<(SiloPublicationRef Reference, SiloCommittedSegment Commit, SiloPublishRecord Record)>
        PublishAndReplicateAsync(SiloHarness silo, SiloArchiveFixture fixture, SiloGroupDraft draft, CancellationToken token, bool requiredOnly = false)
    {
        var published = await silo.PublishAsync(draft).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, published.State);
        var position = silo.PublishPosition(draft.GroupId, draft.RevisionId);
        var commit = await silo.State.ReadCommittedSegmentAsync(position, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Fixture publication did not commit.");
        var publish = silo.PublishRecord(draft.GroupId, draft.RevisionId);
        fixture.Replicate(silo.Local, commit);
        fixture.Replicate(silo.Local, publish.Manifest.Locator);
        foreach (var member in publish.Members.Where(member => member.Required || !requiredOnly))
            fixture.Replicate(silo.Local, member.Locator);
        return (new(publish.GroupId, publish.RevisionId, position, 0), commit, publish);
    }
}
