using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Relay.Core.Report;

namespace Relay.Cli;

internal sealed class LiveReport : ILiveReport
{
    private readonly Lock _gate = new();
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Lazy<string>? _event;
    private bool _final;
    private WebApplication? _app;
    private string? _address;

    public async Task StartAsync(string html, Action<string> log)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.Run(context => HandleAsync(context, html, log));
        await _app.StartAsync().ConfigureAwait(false);
        _address = _app.Urls.Single();
        log($"Live dashboard: {_address}/#key={_key}");
    }

    public void Publish(Func<string> snapshot, bool final)
    {
        // Only a reader serializes the snapshot. Slow readers skip superseded updates.
        lock (_gate)
        {
            if (_final)
            {
                return;
            }

            _final = final;
            _event = new Lazy<string>(() => $"event: {(final ? "final" : "snapshot")}\ndata: {snapshot()}\n\n");
            _changed.SetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private async Task HandleAsync(HttpContext context, string html, Action<string> log)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        if (_address != $"http://{request.Host}" ||
            (request.Headers.Origin.Count != 0 && request.Headers.Origin != _address))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
        }
        else if (!HttpMethods.IsGet(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        }
        else if (request.Path == "/" && !request.QueryString.HasValue)
        {
            response.ContentType = "text/html; charset=utf-8";
            await response.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
        }
        else if (request.Path == "/events" && request.Query.Count == 1 && request.Query["key"] == _key)
        {
            response.ContentType = "text/event-stream";
            try
            {
                await StreamAsync(response, context.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The viewer closed the page.
            }
            catch (Exception)
            {
                log("Live dashboard connection interrupted.");
            }
        }
        else
        {
            response.StatusCode = StatusCodes.Status404NotFound;
        }
    }

    private async Task StreamAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        while (true)
        {
            Lazy<string>? current;
            bool final;
            Task changed;
            lock (_gate)
            {
                current = _event;
                final = _final;
                changed = _changed.Task;
            }

            if (current is not null)
            {
                await response.WriteAsync(current.Value, cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (final)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
