namespace Timesheet.Suite;

/// <summary>
/// With AUTH_LOCAL_LOGIN=false people sign in only through single sign-on: password sign-in, the first-run setup page and
/// password changes answer 404. The pages check the setting too; this also covers form posts that never reach a page.
/// </summary>
public static class LocalLoginGuard
{
    public static IApplicationBuilder UseLocalLoginGuard(this IApplicationBuilder app, SuiteSettings suite)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(suite);
        if (suite.LocalLogin)
        {
            return app;
        }
        return app.Use((context, next) =>
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments("/setup")
                || path.StartsWithSegments("/account/password")
                || (path.StartsWithSegments("/login") && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }
            return next(context);
        });
    }
}
