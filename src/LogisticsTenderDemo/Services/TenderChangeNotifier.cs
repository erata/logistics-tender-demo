namespace LogisticsTenderDemo.Services;

/// <summary>
/// Tells open pages in this process that a tender, its offers or its contract changed, so they can reload
/// from the database. Publish only after the commit, or the pages read the old state.
/// A singleton shared by all users: it carries only an ID and stores no user or session state.
/// </summary>
public sealed class TenderChangeNotifier(ILogger<TenderChangeNotifier> logger)
{
    public event Action<Guid>? Changed;

    public void Publish(Guid tenderId)
    {
        foreach (var handler in Changed?.GetInvocationList().Cast<Action<Guid>>() ?? [])
        {
            // The change is already committed. One broken page must not fail the caller's request.
            try { handler(tenderId); }
            catch (Exception ex) { logger.LogWarning(ex, "A tender change subscriber failed"); }
        }
    }
}
