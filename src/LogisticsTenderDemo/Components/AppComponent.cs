using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace LogisticsTenderDemo.Components;

/// <summary>
/// Base of all components that call services. Reads go through <see cref="LoadAsync"/> and writes through
/// <see cref="ChangeAsync"/>. Each has its own error, because a saved change stays saved when the read after
/// it fails.
/// </summary>
public abstract class AppComponent : ComponentBase, IDisposable
{
    // Never disposed: pending operations still ask for the token after the component is gone, and a source
    // without a timer holds nothing that needs to be released.
    private readonly CancellationTokenSource _disposal = new();
    private int _loadNumber;
    private bool _savedChangeIsNotVisible;

    [CascadingParameter] private Task<AuthenticationState>? AuthenticationState { get; set; }
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = null!;

    /// <summary>Why the last change was rejected, or null.</summary>
    protected string? ActionError { get; set; }

    /// <summary>Why the newest load failed, or null.</summary>
    protected string? LoadError { get; private set; }

    /// <summary>For components that already show data: after a failed reload it may be outdated.</summary>
    protected string? RefreshWarning => LoadError is null ? null
        : (_savedChangeIsNotVisible ? "Your change was saved, but this page" : "This page")
            + " could not be refreshed and may show outdated data. Refresh it before you continue.";

    /// <summary>True while a change runs.</summary>
    protected bool Busy { get; private set; }

    /// <summary>
    /// For the "disabled" attribute of buttons. Prerendered HTML is visible before the circuit is connected.
    /// In that moment a click would do nothing, and a form would be posted the classic way and fail with 400.
    /// </summary>
    protected bool ButtonsDisabled => Busy || !RendererInfo.IsInteractive;

    /// <summary>True from a failed load until the next successful one.</summary>
    protected bool Outdated { get; private set; }

    /// <summary>
    /// For changes that are a decision about the shown data. The services check the current state again, but
    /// they cannot know what the user saw: for example, that a cheaper offer was missing from the list.
    /// </summary>
    protected bool DecisionsDisabled => ButtonsDisabled || Outdated;

    /// <summary>
    /// Reads data and then applies it, but only if no newer load has started in the meantime. Loads overlap
    /// when a parameter changes or another user publishes a change, and they can finish in any order. The
    /// newest load started last, so it has seen every change that was published before.
    /// </summary>
    protected async Task LoadAsync<T>(Func<Actor, CancellationToken, Task<T>> read, Action<T> apply)
    {
        var loadNumber = ++_loadNumber;
        LoadError = null;
        T data = default!;
        var error = await TryAsync(
            async (actor, ct) => data = await read(actor, ct), "Something went wrong. Please try again.");

        if (loadNumber != _loadNumber || _disposal.IsCancellationRequested)
            return;
        LoadError = error;
        Outdated = error is not null;
        if (error is not null)
            return;
        apply(data);
        _savedChangeIsNotVisible = false;
    }

    /// <summary>
    /// Runs a change and then <paramref name="refresh"/>, also after a failure: after a conflict the user must
    /// see the current state. A failed refresh does not affect the result.
    /// </summary>
    /// <returns>True if the change was saved.</returns>
    protected async Task<bool> ChangeAsync(Func<Actor, CancellationToken, Task> change, Func<Task>? refresh = null)
    {
        // A circuit handles events one at a time, but at an await the next event can start. The flag is set
        // before the first await, so a second click returns immediately.
        if (Busy)
            return false;
        Busy = true;
        try
        {
            ActionError = null;
            // Not "please try again": after a lost connection, nobody knows whether the commit arrived.
            ActionError = await TryAsync(
                change, "The result of this action is unknown. Check the current data before you try again.");
            if (_disposal.IsCancellationRequested)
                return false;

            var saved = ActionError is null;
            _savedChangeIsNotVisible = saved;
            if (refresh is not null)
                await refresh();
            return saved;
        }
        finally { Busy = false; }
    }

    /// <summary>Returns null, or the message for the user.</summary>
    private async Task<string?> TryAsync(Func<Actor, CancellationToken, Task> operation, string unexpectedError)
    {
        try
        {
            if (AuthenticationState is null)
                throw new InvalidOperationException("The authentication state is not available.");
            var actor = (await AuthenticationState).User.ToActor();
            await operation(actor, _disposal.Token);
            return null;
        }
        catch (OperationCanceledException) when (_disposal.IsCancellationRequested)
        {
            return null; // The user left the page. The callers check for this.
        }
        catch (DomainException ex)
        {
            return ex.Message;
        }
        catch (Exception ex)
        {
            // The log gets the details, the user does not.
            LoggerFactory.CreateLogger(GetType()).LogError(ex, "Component operation failed");
            return unexpectedError;
        }
    }

    public void Dispose()
    {
        OnDispose();
        _disposal.Cancel();
        GC.SuppressFinalize(this);
    }

    protected virtual void OnDispose() { }
}
