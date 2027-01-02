using Timesheet;
using Timesheet.Hosting;

// The container health check runs the application binary with this argument (the image has no shell or curl).
if (args is ["--health-check", ..])
{
    return await HealthCheck.RunAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8080/health");
}

var builder = WebApplication.CreateBuilder(args);
var app = OrganizationSettings.Folder(builder.Configuration) is { } folder
    ? OrganizationsApp.Build(builder, folder)
    : await TimesheetApp.BuildAsync(builder);
await app.RunAsync();
return 0;

/// <summary>Makes the Program class visible to the tests.</summary>
public partial class Program;
