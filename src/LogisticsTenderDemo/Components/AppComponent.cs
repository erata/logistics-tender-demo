using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace LogisticsTenderDemo.Components;

/// <summary>
/// Shared behaviour of components that call services: current user, cancellation when the component goes
/// away, one place for error messages, and a guard against double clicks.
/// </summary>
public abstract class AppComponent : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _disposal = new();

    [CascadingParameter] private Task<AuthenticationState>? AuthenticationState { get; set; }
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = null!;

    /// <summary>Message for the user, or null.</summary>
    protected string? Error { get; private set; }

    /// <summary>True while an action runs.</summary>
    protected bool Busy { get; private set; }

    /// <summary>
    /// For the "disabled" attribute of buttons. Prerendered HTML is visible before the circuit is connected.
    /// In that moment a click would do nothing, and a form would be posted the classic way and fail with 400.
    /// </summary>
    protected bool ButtonsDisabled => Busy || !RendererInfo.IsInteractive;

    /// <summary>For reads: reports errors but does not block buttons.</summary>
    /// <param name="keepError">True for background reloads, so a message does not vanish before the user reads it.</param>
    protected async Task<bool> LoadAsync(Func<Actor, CancellationToken, Task> load, bool keepError = false)
    {
        if (!keepError)
            Error = null;
        try
        {
            if (AuthenticationState is null)
                throw new InvalidOperationException("The authentication state is not available.");
            var actor = (await AuthenticationState).User.ToActor();
            await load(actor, _disposal.Token);
            return true;
        }
        catch (OperationCanceledException) when (_disposal.IsCancellationRequested)
        {
            return false; // The user left the page.
        }
        catch (DomainException ex)
        {
            Error = ex.Message;
        }
        catch (Exception ex)
        {
            // The log gets the details, the user does not.
            LoggerFactory.CreateLogger(GetType()).LogError(ex, "Component operation failed");
            Error = "Something went wrong. Please try again.";
        }
        return false;
    }

    /// <summary>
    /// For writes. A circuit handles events one at a time, but at an await the next event can start. The
    /// flag is set before the first await, so a second click returns immediately.
    /// </summary>
    protected async Task<bool> RunAsync(Func<Actor, CancellationToken, Task> action)
    {
        if (Busy)
            return false;
        Busy = true;
        try { return await LoadAsync(action); }
        finally { Busy = false; }
    }

    public void Dispose()
    {
        _disposal.Cancel();
        OnDispose();
        GC.SuppressFinalize(this);
    }

    protected virtual void OnDispose() { }
}
