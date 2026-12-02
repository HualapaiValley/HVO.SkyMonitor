using System.Text.Json;

// Reconcile the per-trial rows emitted by TryWriteFiveTrialSummaryAsync at
// 909b8e50. A replacement payload and freshly computed manifest hashes alone
// cannot establish that its measurements belong to the reviewed summary.
internal static class TrialMeasurements
{
    internal static void Check(JsonElement summary, JsonElement evidence, int trial, int trialCount)
    {
        foreach (var concurrency in (ReadOnlySpan<int>)[1, 4, 8])
        {
            var run = Find(evidence, "Performance", "Concurrency", concurrency, 3);
            var scenario = Find(summary, "Performance", "Concurrency", concurrency, 3);
            var row = Find(scenario, "Trials", "Trial", trial, trialCount);
            EqualInteger(row, "Concurrency", concurrency);
            CheckPerformance(run, row);
        }
        foreach (var delay in (ReadOnlySpan<int>)[0, 250, 2000])
        {
            var run = Find(evidence, "DelayedDelete", "ConfiguredDelayMilliseconds", delay, 3);
            var scenario = Find(summary, "DelayedDelete", "DelayMilliseconds", delay, 3);
            var row = Find(scenario, "Trials", "Trial", trial, trialCount);
            EqualInteger(row, "DelayMilliseconds", delay);
            CheckDelayedDelete(run, row);
        }
    }

    private static void CheckPerformance(JsonElement run, JsonElement row)
    {
        var samples = Operations(run, "Samples", 30);
        var p50 = Percentile(samples, 0.50);
        var p95 = Percentile(samples, 0.95);
        foreach (var report in new[] { run, row })
        {
            EqualNumber(report, "P50Milliseconds", p50);
            EqualNumber(report, "P95Milliseconds", p95);
            EqualNumber(report, "MaximumMilliseconds", samples[^1]);
        }
        EqualNumber(row, "OperationsPerSecond", Number(run, "OperationsPerSecond"));
        var resources = Field(run, "Resources");
        EqualInteger(row, "AllocatedBytes", Count(resources, "AllocatedBytes"));
        EqualNumber(row, "ProcessCpuMilliseconds", Number(resources, "ProcessCpuMilliseconds"));
        var peak = Count(resources, "PeakObservedWorkingSetBytes");
        var start = Count(resources, "WorkingSetStartBytes");
        EqualInteger(row, "PeakObservedWorkingSetBytes", peak);
        EqualInteger(row, "PeakWorkingSetAboveStartBytes", peak - start);
        EqualInteger(row, "WorkingSetEndMinusStartBytes", Count(resources, "WorkingSetEndBytes") - start);
        var logBefore = Count(Field(run, "DatabaseGlobalLogCapacityBefore"), "UsedLogSpaceBytes");
        var logAfter = Count(Field(run, "DatabaseGlobalLogCapacityAfter"), "UsedLogSpaceBytes");
        EqualInteger(row, "GlobalDatabaseLogUsedDeltaBytes", logAfter - logBefore);

        var committedDurations = CheckProtocolAndSql(run, row, 30);
        EqualNumber(row, "TransactionP95Milliseconds", Percentile(committedDurations, 0.95));
        var protocol = Field(run, "Protocol");
        var transactions = Field(protocol, "SqlTransactions");
        EqualInteger(row, "TransactionsSuccessfullyStarted", Count(transactions, "SuccessfullyStarted"));
        EqualInteger(row, "TransactionsRolledBack", Count(transactions, "RolledBack"));
        EqualInteger(row, "TransactionsFailed", Count(transactions, "Failed"));
        var store = Field(protocol, "ObjectStore");
        EqualInteger(row, "MinioRequests", Count(store, "Requests"));
        EqualInteger(row, "RequestEntityBytes", Count(store, "RequestEntityBytes"));
        EqualInteger(row, "ResponseEntityBytes", Count(store, "ResponseEntityBytes"));
        EqualInteger(row, "UnknownEntityLengths", checked(Count(store, "UnknownRequestEntityLengths") + Count(store, "UnknownResponseEntityLengths")));
    }

    private static void CheckDelayedDelete(JsonElement run, JsonElement row)
    {
        var operations = Operations(run, "Operations", 8);
        EqualNumber(row, "OperationP50Milliseconds", Percentile(operations, 0.50));
        var writers = ArrayOf(run, "BlockedWriters", 8);
        var writerDurations = new List<double>(8);
        var ordinals = new HashSet<long>();
        foreach (var writer in writers.EnumerateArray())
        {
            var ordinal = Count(writer, "Ordinal");
            if (ordinal >= 8 || !ordinals.Add(ordinal))
            {
                throw new InvalidDataException("BlockedWriters requires eight distinct Ordinal values from 0 through 7.");
            }
            if (Field(writer, "TimedOut").ValueKind != JsonValueKind.False
                || Field(Field(writer, "SqlObservation"), "BlockerIsAttributedRetentionSession").ValueKind != JsonValueKind.True)
            {
                throw new InvalidDataException("BlockedWriters requires TimedOut=false and an attributed retention session.");
            }
            writerDurations.Add(Number(writer, "ElapsedMilliseconds"));
        }
        writerDurations.Sort();
        EqualNumber(row, "WriterP50Milliseconds", Percentile(writerDurations, 0.50));
        EqualInteger(row, "AttributedBlockedWriterObservations", writerDurations.Count);

        var committedDurations = CheckProtocolAndSql(run, row, 8);
        EqualNumber(row, "TransactionP50Milliseconds", Percentile(committedDurations, 0.50));
        var transactions = Field(Field(run, "Protocol"), "SqlTransactions");
        EqualInteger(row, "TransactionsRolledBackOrFailed", checked(Count(transactions, "RolledBack") + Count(transactions, "Failed")));
    }

    private static double[] CheckProtocolAndSql(JsonElement run, JsonElement row, int operationCount)
    {
        var sql = Field(run, "Sql");
        foreach (var key in (ReadOnlySpan<string>)["PeakAttributedSqlSessions", "PeakActiveRequests", "PeakOpenTransactionSessions",
            "PeakSessionApplicationLocks", "PeakBlockedRequests", "PeakActiveTransactionLogBytes"])
        {
            EqualInteger(row, key, Count(sql, key));
        }
        EqualNumber(row, "EffectiveSamplingIntervalMilliseconds", Number(sql, "EffectiveMedianIntervalMilliseconds"));
        EqualNumber(row, "ObservedBatchApplicationLockOccupancyMilliseconds", Number(sql, "ObservedBatchApplicationLockOccupancyMilliseconds"));
        EqualInteger(row, "LogicalObjectBytesRemoved", Count(run, "LogicalObjectBytesRemoved"));
        var protocol = Field(run, "Protocol");
        EqualInteger(row, "EfCommands", Count(protocol, "EfCommands"));
        var store = Field(protocol, "ObjectStore");
        EqualInteger(store, "Deletes", operationCount);
        EqualInteger(row, "MinioDeletes", operationCount);
        var deletes = Durations(store, "DeleteDurationMilliseconds");
        EqualNumber(row, "MinioDeleteP50Milliseconds", Percentile(deletes, 0.50));
        EqualNumber(row, "MinioDeleteP95Milliseconds", Percentile(deletes, 0.95));
        var transactions = Field(protocol, "SqlTransactions");
        EqualInteger(row, "TransactionsCommitted", Count(transactions, "Committed"));
        return Durations(transactions, "CommittedDurationMilliseconds");
    }

    private static double[] Operations(JsonElement run, string name, int count)
    {
        var entries = ArrayOf(run, name, count);
        var times = new double[count];
        var ordinals = new HashSet<long>();
        foreach (var entry in entries.EnumerateArray())
        {
            var ordinal = Count(entry, "Ordinal");
            var outcome = Field(entry, "Outcome");
            if (ordinal >= count || !ordinals.Add(ordinal) || outcome.ValueKind != JsonValueKind.String || !outcome.ValueEquals("Released"))
            {
                throw new InvalidDataException($"{name} requires distinct ordinals and Outcome=Released.");
            }
            times[ordinal] = Number(entry, "DurationMilliseconds");
        }
        Array.Sort(times);
        return times;
    }

    private static double[] Durations(JsonElement element, string name)
    {
        var values = ArrayOf(element, name);
        if (values.GetArrayLength() == 0)
        {
            throw new InvalidDataException($"Empty duration series '{name}'.");
        }
        return values.EnumerateArray().Select(item => NonnegativeNumber(item, name)).Order().ToArray();
    }

    // The evidence writer uses nearest-rank percentiles, including for even-sized samples.
    private static double Percentile(IReadOnlyList<double> sorted, double fraction)
        => sorted[(int)Math.Ceiling(sorted.Count * fraction) - 1];

    private static JsonElement Find(JsonElement parent, string list, string key, int id, int count)
    {
        var found = default(JsonElement);
        foreach (var item in ArrayOf(parent, list, count).EnumerateArray())
        {
            if (Count(item, key) == id)
            {
                if (found.ValueKind != JsonValueKind.Undefined)
                {
                    throw new InvalidDataException($"Duplicate {key}={id} in '{list}'.");
                }
                found = item;
            }
        }
        return found.ValueKind == JsonValueKind.Undefined
            ? throw new InvalidDataException($"Missing {key}={id} in '{list}'.")
            : found;
    }

    private static JsonElement Field(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
            ? value : throw new InvalidDataException($"Missing measurement property '{name}'.");

    private static JsonElement ArrayOf(JsonElement parent, string name, int? count = null)
    {
        var values = Field(parent, name);
        if (values.ValueKind != JsonValueKind.Array || (count.HasValue && values.GetArrayLength() != count))
        {
            throw new InvalidDataException($"Invalid measurement array '{name}'.");
        }
        return values;
    }

    private static long Count(JsonElement parent, string name)
    {
        var field = Field(parent, name);
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count) && count >= 0
            ? count : throw new InvalidDataException($"Invalid nonnegative integer '{name}'.");
    }

    private static double Number(JsonElement parent, string name) => NonnegativeNumber(Field(parent, name), name);

    private static double NonnegativeNumber(JsonElement field, string name)
        => field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0
            ? value : throw new InvalidDataException($"Invalid finite nonnegative measurement '{name}'.");

    private static void EqualNumber(JsonElement row, string name, double actual)
    {
        if (Number(row, name) != actual)
        {
            throw new InvalidDataException($"Trial measurement mismatch for '{name}'.");
        }
    }

    private static void EqualInteger(JsonElement row, string name, long actual)
    {
        // Derived log and working-set deltas can legitimately be negative.
        var field = Field(row, name);
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var expected) || expected != actual)
        {
            throw new InvalidDataException($"Trial integer mismatch for '{name}'.");
        }
    }
}
