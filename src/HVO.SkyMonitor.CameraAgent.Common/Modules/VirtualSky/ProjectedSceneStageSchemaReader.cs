using System.Buffers;
using System.Text.Json;
using HVO.SkyMonitor.Astronomy;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

/// <summary>Reads only top-level declarations. Canonical ordering can put the entire objects array first.</summary>
internal sealed class ProjectedSceneStageSchemaReader
{
    private const int ChunkSize = 16 * 1024;
    private const int MaximumDepth = 512;
    private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = MaximumDepth });
    private bool _schemaValue;
    private Schema _declaration = Schema.Debris;

    private enum Schema { Current, Future, Debris, Indeterminate }

    // Immediate rename already needs the bounded bytes for the integrity ledger and conflict check.
    internal static bool CanReclaim(ReadOnlySpan<byte> bytes)
        => new ProjectedSceneStageSchemaReader().Scan(bytes, true, out _) is Schema.Current or Schema.Debris;

    internal static async ValueTask<bool> CanReclaimAsync(SafeFileHandle file, CancellationToken cancellationToken)
    {
        var length = RandomAccess.GetLength(file);
        var limit = (int)Math.Min(length, ProjectedSceneJson.MaximumPayloadBytes);
        var scanner = new ProjectedSceneStageSchemaReader();
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        var offset = 0;
        var retained = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(buffer.Length - retained, limit - offset);
                if (count > 0)
                {
                    var read = await RandomAccess.ReadAsync(file, buffer.AsMemory(retained, count), offset, cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("Projected-scene stage ended during schema inspection.");
                    offset += read;
                    retained += read;
                }

                var schema = scanner.Scan(buffer.AsSpan(0, retained), offset == length, out var consumed);
                if (schema is not null || offset == limit)
                {
                    if (RandomAccess.GetLength(file) != length)
                        throw new InvalidDataException("Projected-scene stage changed during schema inspection.");
                    // An oversized file can establish a future schema or malformed syntax within the bound.
                    // An unfinished prefix at the bound cannot establish that deletion is safe.
                    return schema is Schema.Current or Schema.Debris;
                }

                retained -= consumed;
                buffer.AsSpan(consumed, retained).CopyTo(buffer);
                if (retained == buffer.Length)
                {
                    // Utf8JsonReader must see one whole token. Grow only for a split token, up to the payload bound.
                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(limit, buffer.Length * 2));
                    buffer.AsSpan(0, retained).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Schema? Scan(ReadOnlySpan<byte> bytes, bool final, out int consumed)
    {
        consumed = 0;
        var reader = new Utf8JsonReader(bytes, final, _state);
        try
        {
            while (reader.Read())
            {
                if (reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.EndObject))
                    return Schema.Debris;
                if (reader.CurrentDepth == MaximumDepth - 1 && reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                    return Schema.Indeterminate;
                if (reader.CurrentDepth != 1) continue;
                if (_schemaValue && reader.TokenType == JsonTokenType.String)
                {
                    if (reader.ValueTextEquals(StagedProjectedSceneDocument.CurrentSchemaVersion))
                    {
                        if (_declaration == Schema.Debris) _declaration = Schema.Current;
                    }
                    else
                    {
                        // Preserve a declared future stage even if its remaining shape is unreadable.
                        // Other declarations are ambiguous only if the document is otherwise well formed.
                        var schema = reader.GetString()!;
                        if (schema.StartsWith("projected-scene-stage-v", StringComparison.Ordinal) ||
                            schema.StartsWith("projected-scene-cleanup-marker-v", StringComparison.Ordinal))
                            return Schema.Future;
                        _declaration = Schema.Indeterminate;
                    }
                }
                _schemaValue = reader.TokenType == JsonTokenType.PropertyName &&
                    (reader.ValueTextEquals("schemaVersion"u8) || reader.ValueTextEquals("schema"u8));
            }
            _state = reader.CurrentState;
            consumed = checked((int)reader.BytesConsumed);
            if (!final) return null;
            return _declaration;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return Schema.Debris;
        }
    }
}
