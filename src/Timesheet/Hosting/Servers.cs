using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;

namespace Timesheet.Hosting;

/// <summary>An application that can be given requests.</summary>
internal interface IRequestHandler
{
    object Create(IFeatureCollection features);

    Task ProcessAsync(object context);

    void Dispose(object context, Exception? exception);
}

internal sealed class RequestHandler<TContext>(IHttpApplication<TContext> application) : IRequestHandler
    where TContext : notnull
{
    public object Create(IFeatureCollection features) => application.CreateContext(features);

    public Task ProcessAsync(object context) => application.ProcessRequestAsync((TContext)context);

    public void Dispose(object context, Exception? exception) => application.DisposeContext((TContext)context, exception);
}

/// <summary>
/// The server of one organization's application. It listens to nothing: the requests come from <see cref="ChoosingServer"/>. Stopping waits for the
/// requests that are being answered, as a server that listens does.
/// </summary>
internal sealed class InnerServer : IServer
{
    private readonly TaskCompletionSource empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IRequestHandler? handler;

    /// <summary>The requests that are being answered, and one more until the server is stopped.</summary>
    private int open = 1;

    public IFeatureCollection Features { get; } = new FeatureCollection();

    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
        where TContext : notnull
    {
        handler = new RequestHandler<TContext>(application);
        return Task.CompletedTask;
    }

    /// <summary>Takes a request, unless the application has been stopped. Every request taken must be given back with <see cref="Done"/>.</summary>
    public IRequestHandler? Take()
    {
        for (var now = Volatile.Read(ref open); now > 0; now = Volatile.Read(ref open))
        {
            if (Interlocked.CompareExchange(ref open, now + 1, now) == now)
            {
                return handler;
            }
        }
        return null;
    }

    public void Done()
    {
        if (Interlocked.Decrement(ref open) == 0)
        {
            empty.TrySetResult();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Done();
        try
        {
            await empty.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The same as with a server that listens: what has not ended in time is left.
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// The server that listens, in front of every organization. This is the one place that decides whose a request is: the Host header is looked up
/// among the addresses in the files of the organizations, and nothing else that the browser sends has a part in it. An address that belongs to
/// nobody gets to no organization, but to the small application of the process itself.
/// </summary>
internal sealed class ChoosingServer(IServer listener, Organizations organizations) : IServer
{
    public IFeatureCollection Features => listener.Features;

    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
        where TContext : notnull => listener.StartAsync(new Chooser(new RequestHandler<TContext>(application), organizations), cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => listener.StopAsync(cancellationToken);

    public void Dispose() => listener.Dispose();

    private sealed record Chosen(IRequestHandler Handler, object Context, InnerServer? Server);

    private sealed class Chooser(IRequestHandler own, Organizations organizations) : IHttpApplication<Chosen>
    {
        public Chosen CreateContext(IFeatureCollection contextFeatures)
        {
            // One header with one value. Two would be two answers to the question whose the request is.
            var host = contextFeatures.GetRequiredFeature<IHttpRequestFeature>().Headers.Host;
            var server = host.Count == 1 ? organizations.Find(host[0]!) : null;
            if (server?.Take() is { } handler)
            {
                try
                {
                    return new(handler, handler.Create(contextFeatures), server);
                }
                catch
                {
                    server.Done();
                    throw;
                }
            }
            return new(own, own.Create(contextFeatures), null);
        }

        public Task ProcessRequestAsync(Chosen context) => context.Handler.ProcessAsync(context.Context);

        public void DisposeContext(Chosen context, Exception? exception)
        {
            try
            {
                context.Handler.Dispose(context.Context, exception);
            }
            finally
            {
                context.Server?.Done();
            }
        }
    }
}
