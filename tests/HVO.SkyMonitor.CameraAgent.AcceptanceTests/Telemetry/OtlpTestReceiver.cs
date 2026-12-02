using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Telemetry;

/// <summary>Receives real protobuf requests on an OS-assigned loopback port.</summary>
internal sealed class OtlpTestReceiver : IAsyncDisposable
{
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ExportSignal metrics = new();
    private readonly ExportSignal traces = new();
    private readonly WebApplication server;

    private volatile bool stall;
    private ExpectedTrace? expectedTrace;

    internal OtlpTestReceiver()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        server = builder.Build();
        server.MapPost("/v1/{signal}", ReceiveAsync);
    }

    internal string Endpoint => server.Urls.Single();

    internal Task StartAsync() => server.StartAsync();
    internal Task StopAsync() => server.StopAsync();
    internal void Stall() => stall = true;
    internal Task WaitForWarmExportsAsync()
        => Task.WhenAll(metrics.Warmed.Task, traces.Warmed.Task).WaitAsync(TimeSpan.FromSeconds(5));
    internal Task<CancellationToken[]> WaitForStalledExportsAsync(CancellationToken token)
        => Task.WhenAll(metrics.Held.Task, traces.Held.Task).WaitAsync(token);
    internal Task<CancellationToken> WaitForStalledTraceAsync(CancellationToken token)
        => traces.Held.Task.WaitAsync(token);
    internal Task WaitForRecoveredExportsAsync()
        => Task.WhenAll(metrics.Rejected.Task, traces.Rejected.Task, metrics.Recovered.Task, traces.Recovered.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));
    internal Task WaitForRecoveredTraceAsync(TimeSpan timeout)
        => Task.WhenAll(traces.Rejected.Task, traces.Recovered.Task).WaitAsync(timeout);
    internal Task ExpectTrace(string spanName)
    {
        var expected = new ExpectedTrace(Encoding.UTF8.GetBytes(spanName));
        Volatile.Write(ref expectedTrace, expected);
        return expected.Received.Task;
    }
    internal void Recover() => release.TrySetResult();

    private async Task ReceiveAsync(HttpContext context, string signal)
    {
        if (context.Request.ContentType != "application/x-protobuf")
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        var expected = signal == "traces" ? Volatile.Read(ref expectedTrace) : null;
        using var body = expected is null ? null : new MemoryStream();
        await context.Request.Body.CopyToAsync(body ?? Stream.Null, context.RequestAborted).ConfigureAwait(false);
        var export = signal switch { "metrics" => metrics, "traces" => traces, _ => null };
        if (stall && !release.Task.IsCompleted)
        {
            var firstHeld = export?.Held.TrySetResult(context.RequestAborted) == true;
            await release.Task.WaitAsync(context.RequestAborted).ConfigureAwait(false);
            context.RequestAborted.ThrowIfCancellationRequested();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.CompleteAsync().ConfigureAwait(false);
            if (firstHeld) export!.Rejected.TrySetResult();
            return;
        }
        // An empty protobuf message is a successful Export*ServiceResponse.
        context.Response.ContentType = "application/x-protobuf";
        context.Response.ContentLength = 0;
        if (export is not null)
        {
            var acknowledged = release.Task.IsCompleted ? export.Recovered : export.Warmed;
            await context.Response.CompleteAsync().ConfigureAwait(false);
            acknowledged.TrySetResult();

            // The named test span is a UTF-8 string in the protobuf body. Earlier batches cannot satisfy this receipt.
            if (expected is not null && body is not null && body.GetBuffer().AsSpan(0, (int)body.Length).IndexOf(expected.SpanName) >= 0)
            {
                Interlocked.CompareExchange(ref expectedTrace, null, expected);
                expected.Received.TrySetResult();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Recover();
        await server.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class ExportSignal
    {
        internal readonly TaskCompletionSource Warmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<CancellationToken> Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record ExpectedTrace(byte[] SpanName)
    {
        internal readonly TaskCompletionSource Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
