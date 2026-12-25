using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Timesheet.Domain;
using Timesheet.Work;

namespace Timesheet.Auth;

public static class CurrentUser
{
    public static int Id(this ClaimsPrincipal principal) => int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    public static bool IsAdmin(this ClaimsPrincipal principal) => principal.IsInRole(nameof(UserRole.Admin));

    public static bool IsSupervisor(this ClaimsPrincipal principal) => principal.IsInRole(nameof(UserRole.Supervisor)) || principal.IsAdmin();

    /// <summary>
    /// The person behind a session, read from the database for every action: a page may stay open for hours, and a role
    /// that was taken away or an account that was closed must stop working at once.
    /// </summary>
    public static async Task<Actor> ActorAsync(this AccountService accounts, ClaimsPrincipal principal, CancellationToken ct = default) =>
        await accounts.ValidateAsync(principal, ct) is { } user ? Actor.For(user) : throw new WorkException("signed_out");
}

/// <summary>Checks the account of every open page each minute, so that a closed account's pages end by themselves.</summary>
public sealed class RevalidatingAuthStateProvider(ILoggerFactory loggerFactory, AccountService accounts) : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken) =>
        authenticationState.User.Identity?.IsAuthenticated != true || await accounts.ValidateAsync(authenticationState.User, cancellationToken) is not null;
}
