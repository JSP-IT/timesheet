using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Timesheet.Hosting;

/// <summary>The process when it serves several organizations: the port, the applications of the organizations, and an answer for the rest.</summary>
internal static class OrganizationsApp
{
    public static WebApplication Build(WebApplicationBuilder builder, string folder)
    {
        OrganizationSettings.CheckProcess(builder.Configuration);
        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException($"Invalid configuration: {OrganizationSettings.FolderKey} is not a folder: {folder}.");
        }
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Organizations>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Organizations>());

        // The server that listens stays as it is. Only what it hands the requests to is changed.
        var listener = builder.Services.Last(service => service.ServiceType == typeof(IServer));
        builder.Services.Remove(listener);
        builder.Services.AddSingleton<IServer>(services => new ChoosingServer(
            (IServer)(listener.ImplementationInstance ?? listener.ImplementationFactory?.Invoke(services) ?? ActivatorUtilities.CreateInstance(services, listener.ImplementationType!)),
            services.GetRequiredService<Organizations>()));

        var app = builder.Build();
        app.Run(async context =>
        {
            var organizations = app.Services.GetRequiredService<Organizations>();
            context.Response.Headers.CacheControl = "no-store";
            if (organizations.Has(context.Request.Host.Value ?? ""))
            {
                // It is starting, or it did not start: the log tells why.
                context.Response.Headers.RetryAfter = "10";
                await AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, "Timesheet is not available just now. Try again in a moment.");
            }
            else if (context.Request.Path == "/health")
            {
                // The health of the process. Each organization has its own at its own address, and a fault in one does not start the others again.
                await AnswerAsync(context, organizations.Ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable, organizations.Ready ? "Healthy" : "Starting");
            }
            else
            {
                await AnswerAsync(context, StatusCodes.Status404NotFound, "There is nothing at this address.");
            }
        });
        return app;
    }

    private static Task AnswerAsync(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(text);
    }
}
