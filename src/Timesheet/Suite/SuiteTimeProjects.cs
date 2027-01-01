using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Timesheet.Work;

namespace Timesheet.Suite;

public sealed record TimeProject(string Id, string Title, string Url);

public sealed record TimeProjectResponse(int Contract, string App, string Name, TimeProject Project);

/// <summary>
/// Opens a project of Project Management here for another app that just made it, such as Quotation Calculator (integration
/// contract 1), so that hours can be recorded on it at once. The same request again gives the same project.
/// </summary>
public static class SuiteTimeProjects
{
    public const string Path = "/api/suite/time-projects";

    public const long MaxRequestBytes = 64 * 1024;

    public static void Map(IEndpointRouteBuilder app) =>
        app.MapPost(Path, (HttpContext http, AdminService admin, SuiteSettings suite, CancellationToken ct) =>
            SuiteApi.RunAsync(http, "error.suite_time_project_admin", async caller =>
            {
                SuiteProject source;
                try
                {
                    using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
                    source = Read(body.RootElement, caller.Language);
                }
                catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
                {
                    return SuiteErrors.Problem(e.StatusCode, "too_large", caller.T("error.suite_too_large"), "The request body is too large.");
                }
                catch (InvalidDocumentException e)
                {
                    return SuiteApi.Invalid(caller, e.Message);
                }
                // InvalidOperationException: a text that is not valid Unicode.
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    return SuiteApi.Invalid(caller, "The body must be valid JSON.");
                }
                var (project, isNew) = await admin.OpenProjectAsync(caller.Actor, source, ct);
                return Results.Json(new TimeProjectResponse(1, SuiteSettings.App, caller.T("app.name"),
                        new(SuiteIds.Own(project), project.Name, $"{suite.PublicUrl}/admin/projects?edit={project.Id}")),
                    statusCode: isNew ? StatusCodes.Status201Created : StatusCodes.Status200OK);
            })).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

    /// <summary>The project and its customer. Fields that are not in the contract, such as an email address, are left unread.</summary>
    private static SuiteProject Read(JsonElement root, string language)
    {
        if (Part(root, "project") is not { } project)
        {
            throw new InvalidDocumentException("The body must be a JSON object with project.");
        }
        if (Line(project, "app", 40, "project.app") != SuiteProjects.App)
        {
            throw new InvalidDocumentException($"project.app must be {SuiteProjects.App}.");
        }
        var billable = root.TryGetProperty("billable", out var value) && value.ValueKind != JsonValueKind.Null ? value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDocumentException("billable must be true or false."),
        } : false;
        var code = Line(project, "code", 30, "project.code");
        return new(Id(project, "project.id"), Name(project, "project.name"), code.Length > 0 ? code : null, billable, SuiteCalls.Url(project), Part(root, "customer") is { } customer
            ? Customer(customer, language) : null);
    }

    private static DirectoryCustomer Customer(JsonElement customer, string language)
    {
        var app = Line(customer, "app", 40, "customer.app");
        return SuiteIds.IsApp(app)
            ? new(Name(customer, "customer.name"), Line(customer, "businessId", 50, "customer.businessId"), app, SuiteApps.Name(app, language), SuiteCalls.Url(customer), Id(customer, "customer.id"))
            : throw new InvalidDocumentException("customer.app must be the id of an app.");
    }

    /// <summary>The object, or null when it is missing or null.</summary>
    private static JsonElement? Part(JsonElement root, string name) =>
        root.ValueKind != JsonValueKind.Object ? throw new InvalidDocumentException("The body must be a JSON object.")
        : !root.TryGetProperty(name, out var part) || part.ValueKind == JsonValueKind.Null ? null
        : part.ValueKind == JsonValueKind.Object ? part : throw new InvalidDocumentException($"{name} must be an object.");

    private static string Id(JsonElement of, string path) =>
        Line(of, "id", 80, path) is var id && SuiteIds.IsId(id) ? id : throw new InvalidDocumentException($"{path} must be an id.");

    private static string Name(JsonElement of, string path) =>
        Line(of, "name", 200, path) is { Length: > 0 } name ? name : throw new InvalidDocumentException($"{path} must have 1 to 200 characters.");

    /// <summary>A text on one line, empty when it is missing or null.</summary>
    private static string Line(JsonElement of, string name, int max, string path) =>
        !of.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ? ""
        : SuiteCalls.Line(of, name, max) ?? throw new InvalidDocumentException($"{path} must be a text of at most {max} characters.");
}
