using System.Collections.Frozen;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting.Server;

namespace Timesheet.Hosting;

/// <summary>
/// Keeps an application for each file in the folder of ORGANIZATIONS_PATH. Every organization has all of its own: settings, database, sign-in,
/// keys, caches and background work. They share the program in memory, the process and the port. The folder is read again every few seconds: a new
/// file starts an organization, a changed one starts it again, and a removed one stops it. Its data stays.
/// </summary>
internal sealed partial class Organizations(IConfiguration process, IHostEnvironment environment, ILoggerFactory logs, ILogger<Organizations> logger, TimeProvider time,
    IHostApplicationLifetime lifetime, Action<OrganizationSettings, IServiceCollection>? services = null)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>How soon one that did not start is tried again, for example because its database was away.</summary>
    public static readonly TimeSpan TryAgain = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim reading = new(1);
    private readonly string folder = OrganizationSettings.Folder(process)!;
    private readonly Dictionary<string, Running> known = new(StringComparer.Ordinal);
    private FrozenDictionary<string, InnerServer?> hosts = FrozenDictionary<string, InnerServer?>.Empty;

    private sealed record Running(string Digest, OrganizationSettings? Settings, WebApplication? App, InnerServer? Server, DateTimeOffset At);

    /// <summary>The files have been read once and every organization has been started or its fault has been logged.</summary>
    public bool Ready { get; private set; }

    /// <summary>The application that answers at a host, or null.</summary>
    public InnerServer? Find(string host) => hosts.GetValueOrDefault(OrganizationSettings.HostName(host));

    /// <summary>The host belongs to an organization, also when its application does not run.</summary>
    public bool Has(string host) => hosts.ContainsKey(OrganizationSettings.HostName(host));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The pages in people's browsers keep connections open. They are closed here when the process begins to stop, not after the server that listens has
        // waited for them.
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var stopping = either.Token;
        try
        {
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                await ReadAsync(stopping);
                Ready = true;
            }
            while (await timer.WaitForNextTickAsync(stopping));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The process is stopping.
        }
        finally
        {
            hosts = FrozenDictionary<string, InnerServer?>.Empty;
            await Task.WhenAll(known.Values.Select(StopAsync));
        }
    }

    /// <summary>Reads the folder and starts and stops what has changed in it.</summary>
    internal async Task ReadAsync(CancellationToken ct)
    {
        await reading.WaitAsync(ct);
        try
        {
            await ReadOnceAsync(ct);
        }
        finally
        {
            reading.Release();
        }
    }

    public override void Dispose()
    {
        reading.Dispose();
        base.Dispose();
    }

    private async Task ReadOnceAsync(CancellationToken ct)
    {
        Dictionary<string, byte[]> files;
        try
        {
            files = Directory.EnumerateFiles(folder).Select(path => (Name: OrganizationSettings.NameOf(path), Path: path)).Where(f => f.Name is not null)
                .ToDictionary(f => f.Name!, f => File.ReadAllBytes(f.Path), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Those that run go on. An unreadable folder is not the same as an empty one.
            LogFolder(logger, ex.Message);
            return;
        }

        foreach (var name in known.Keys.Except(files.Keys).ToList())
        {
            await StopAsync(name);
            known.Remove(name);
            Publish();
            LogStopped(logger, name);
        }
        foreach (var (name, file) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var digest = Convert.ToHexString(SHA256.HashData(file));
            if (known.TryGetValue(name, out var old) && old.Digest == digest && (old.App is not null || time.GetUtcNow() < old.At + TryAgain))
            {
                continue;
            }
            await StopAsync(name);
            known[name] = await StartAsync(name, digest, file, ct);
            Publish();
        }
    }

    private async Task<Running> StartAsync(string name, string digest, byte[] file, CancellationToken ct)
    {
        OrganizationSettings? settings = null;
        WebApplication? app = null;
        try
        {
            using var stream = new MemoryStream(file);
            settings = OrganizationSettings.Load(name, stream, process);
            // The one that has the address or the database keeps it, whatever the file of another says.
            foreach (var (other, its) in known.Where(k => k.Key != name && k.Value.Settings is not null).Select(k => (k.Key, k.Value.Settings!)))
            {
                if (its.Hosts.Intersect(settings.Hosts, StringComparer.Ordinal).FirstOrDefault() is { } host)
                {
                    settings = null;
                    throw new InvalidOperationException($"{host} is already the address of {other}.");
                }
                if (its.Database == settings.Database)
                {
                    settings = null;
                    throw new InvalidOperationException($"The database is already that of {other}.");
                }
            }
            var server = new InnerServer();
            app = await BuildAsync(settings, server);
            await app.StartAsync(ct);
            LogStarted(logger, name);
            return new(digest, settings, app, server, time.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The fault of one organization does not stop the others.
            LogFailed(logger, name, ex.GetType().Name, ex.Message);
            if (app is not null)
            {
                await app.DisposeAsync();
                settings?.CloseConnections();
            }
            return new(digest, settings, null, null, time.GetUtcNow());
        }
    }

    private async Task<WebApplication> BuildAsync(OrganizationSettings settings, InnerServer server)
    {
        Directory.CreateDirectory(settings.Values["DataProtection:KeysPath"]!);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = environment.ApplicationName, ContentRootPath = environment.ContentRootPath, EnvironmentName = environment.EnvironmentName });
        // Only the settings of this organization: not the environment of the process, its arguments or its files.
        ((IConfigurationBuilder)builder.Configuration).Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings.Values);
        builder.Logging.ClearProviders().AddProvider(new PrefixedLogs(settings.Name, logs));
        builder.Services.AddSingleton<IServer>(server).AddSingleton<IHostLifetime, InnerLifetime>();
        services?.Invoke(settings, builder.Services);
        return await TimesheetApp.BuildAsync(builder);
    }

    /// <summary>
    /// Stops the application of an organization. Its address answers 503 until the organization has been started again or taken away, so an
    /// address that answers 404 tells that nothing uses its database any more.
    /// </summary>
    private async Task StopAsync(string name)
    {
        if (known.TryGetValue(name, out var old) && old.App is not null)
        {
            known[name] = old with { App = null, Server = null };
            Publish();
            await StopAsync(old);
        }
    }

    private static async Task StopAsync(Running running)
    {
        if (running.App is { } app)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(limit.Token);
            await app.DisposeAsync();
            // The process keeps connections open for the next time. They would go on with the old file after the data has been replaced or deleted.
            running.Settings!.CloseConnections();
        }
    }

    private void Publish() =>
        hosts = known.Values.Where(r => r.Settings is not null).SelectMany(r => r.Settings!.Hosts.Select(host => (host, r.Server))).ToFrozenDictionary(h => h.host, h => h.Server, StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Organization {Name} started")]
    private static partial void LogStarted(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Organization {Name} stopped: its file is gone. Its data stays")]
    private static partial void LogStopped(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "Organization {Name} does not run: {Kind}: {Reason}")]
    private static partial void LogFailed(ILogger logger, string name, string kind, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The folder of the organizations cannot be read: {Reason}")]
    private static partial void LogFolder(ILogger logger, string reason);

    /// <summary>The applications start and stop with the process, which alone listens to the signals of the system.</summary>
    private sealed class InnerLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The log of the process, with the name of the organization on every line.</summary>
    private sealed class PrefixedLogs(string name, ILoggerFactory logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Prefixed(name, logs.CreateLogger(categoryName));

        public void Dispose()
        {
        }

        private sealed class Prefixed(string name, ILogger inner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => inner.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                inner.Log(logLevel, eventId, state, exception, (s, e) => $"[{name}] {formatter(s, e)}");
        }
    }
}
