namespace Timesheet.Suite;

/// <summary>
/// Error answers of the JSP-IT Business Suite endpoints. Every error body has <c>error</c>, a stable snake_case code
/// that is never translated, and <c>message</c>, a text in the language of Accept-Language, as the interoperability
/// standard asks. The checks of the endpoints (sign-in, role, parameters) answer RFC 9457 problem details
/// (<c>application/problem+json</c>) with the two as extension members; the import answers the plain JSON objects of
/// the suite contract (<c>{"error", "detail"}</c>), with <c>message</c> added.
/// </summary>
public static class SuiteErrors
{
    /// <summary>A problem details answer with <c>error</c> and <c>message</c>; <paramref name="title"/> is the English summary.</summary>
    public static IResult Problem(int status, string code, string message, string? title = null) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["error"] = code, ["message"] = message });
}
