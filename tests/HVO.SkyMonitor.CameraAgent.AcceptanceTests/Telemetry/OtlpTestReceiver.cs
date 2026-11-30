using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Telemetry;

/// <summary>Receives real protobuf requests on an OS-assigned loopback port.</summary>
internal sealed class OtlpTestReceiver : IAsyncDisposable
{
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource traceEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource metricsRecovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource tracesRecovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebApplication server;

    private int acknowledged;
    private int pendingTraces;
    private int unavailable;
    private volatile bool stall;

    internal OtlpTestReceiver()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        server = builder.Build();
        server.MapPost("/v1/{signal}", ReceiveAsync);
    }

    internal string Endpoint => server.Urls.Single();

    internal int Acknowledged => Volatile.Read(ref acknowledged);
    internal int PendingTraces => Volatile.Read(ref pendingTraces);
    internal int Unavailable => Volatile.Read(ref unavailable);
    internal Task StartAsync() => server.StartAsync();
    internal Task StopAsync() => server.StopAsync();
    internal void Stall() => stall = true;
    internal Task WaitForStalledExportsAsync(CancellationToken token) => Task.WhenAll(entered.Task, traceEntered.Task).WaitAsync(token);
    internal Task WaitForRecoveredExportsAsync() => Task.WhenAll(metricsRecovered.Task, tracesRecovered.Task).WaitAsync(TimeSpan.FromSeconds(5));
    internal void Recover() => release.TrySetResult();

    private async Task ReceiveAsync(HttpContext context, string signal)
    {
        if (context.Request.ContentType != "application/x-protobuf")
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted).ConfigureAwait(false);
        if (stall && !release.Task.IsCompleted)
        {
            if (signal == "metrics") entered.TrySetResult();
            if (signal == "traces")
            {
                Interlocked.Increment(ref pendingTraces);
                traceEntered.TrySetResult();
            }
            try
            {
                await release.Task.WaitAsync(context.RequestAborted).ConfigureAwait(false);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                Interlocked.Increment(ref unavailable);
            }
            finally
            {
                if (signal == "traces") Interlocked.Decrement(ref pendingTraces);
            }
            return;
        }
        if (signal == "metrics") Interlocked.Increment(ref acknowledged);
        if (release.Task.IsCompleted)
        {
            if (signal == "metrics") metricsRecovered.TrySetResult();
            if (signal == "traces") tracesRecovered.TrySetResult();
        }
        // An empty protobuf message is a successful Export*ServiceResponse.
        context.Response.ContentType = "application/x-protobuf";
        context.Response.ContentLength = 0;
    }

    public async ValueTask DisposeAsync()
    {
        Recover();
        await server.DisposeAsync().ConfigureAwait(false);
    }
}
