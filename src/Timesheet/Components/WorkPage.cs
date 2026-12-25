using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Timesheet.Auth;
using Timesheet.Localization;
using Timesheet.Work;

namespace Timesheet.Components;

/// <summary>A page that acts as the signed-in person and shows a refusal as a message.</summary>
public abstract class WorkPage : ComponentBase
{
    [CascadingParameter]
    protected Task<AuthenticationState> AuthState { get; set; } = default!;

    [Inject]
    private AccountService Accounts { get; set; } = default!;

    [Inject]
    private Text Texts { get; set; } = default!;

    /// <summary>The key of the last refusal, or null.</summary>
    protected string? Refusal { get; private set; }

    protected string? Message => Refusal is null ? null : Texts["error." + Refusal];

    /// <summary>Runs an action as the person. Returns false, with a message, when it was refused.</summary>
    protected async Task<bool> TryAsync(Func<Actor, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Refusal = null;
        try
        {
            await action(await Accounts.ActorAsync((await AuthState).User));
            return true;
        }
        catch (WorkException e)
        {
            Refusal = e.Key;
            return false;
        }
    }
}
