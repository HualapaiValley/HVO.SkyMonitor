using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class CaptureSatelliteIntegrationTests
{
    [TestMethod]
    public async Task CausalSatellite_RetainedReaderWithholdsOnMissingMismatchedAndQuarantinedProducts()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var fixture = new CaptureSatelliteFixture();
            using var provider = CreateProvider(root, fixture, new Clock(fixture.Descriptor.Timing.DurableIngressUtc));
            var config = Configuration(root, fixture);
            var receipt = await CaptureAsync(provider, config, fixture).ConfigureAwait(false);
            var lane = await ProcessAsync(provider, config).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, lane.Outcome, lane.Reason);
            var capture = CausalSatelliteCaptureV1.FromDescriptor(receipt.Manifest.Descriptor);
            var reader = provider.GetRequiredService<ICausalSatelliteInputReader>();
            var processing = provider.GetRequiredService<SqliteCaptureProcessingStore>();
            var outputs = await processing.ReadNodeAsync(capture.CaptureId, "satellite", token).ConfigureAwait(false);
            Assert.IsNotNull(outputs);
            var prediction = outputs.Outputs.Single(static output => output.ProductSchemaVersion == CaptureOrbitalPredictionJson.SchemaVersion);
            var evidence = outputs.Outputs.Single(static output => output.ProductSchemaVersion == CaptureSatelliteProducts.InputSchema);

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
                Pooling = false
            }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var mismatch = connection.CreateCommand();
            mismatch.CommandText = "UPDATE processing_outputs SET variant = 'mismatched-variant' WHERE output_identity_sha256 = $id";
            mismatch.Parameters.AddWithValue("$id", prediction.OutputIdentitySha256);
            Assert.AreEqual(1, await mismatch.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var damaged = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, damaged.Prediction!.Reason);

            using var hideResult = connection.CreateCommand();
            hideResult.CommandText = "UPDATE processing_outputs SET product_schema_version = 'unrecognized-prediction-schema-v1' WHERE output_identity_sha256 = $id";
            hideResult.Parameters.AddWithValue("$id", prediction.OutputIdentitySha256);
            Assert.AreEqual(1, await hideResult.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var waiting = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, waiting.Waiting);
            Assert.IsNull(waiting.Prediction);

            using var quarantine = connection.CreateCommand();
            quarantine.CommandText = "UPDATE processing_outputs SET availability_state = 'Quarantined' WHERE output_identity_sha256 = $id";
            quarantine.Parameters.AddWithValue("$id", evidence.OutputIdentitySha256);
            Assert.AreEqual(1, await quarantine.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var quarantined = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, quarantined.Prediction!.Reason);
            Assert.IsNull(quarantined.Prediction.Product);
        }
        finally { Directory.Delete(root, true); }
    }
}
