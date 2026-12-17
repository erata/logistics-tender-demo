using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Components;

namespace LogisticsTenderDemo.Components.Shared;

public partial class OfferList(IOfferService offerService, TenderChangeNotifier notifier) : AppComponent
{
    private IReadOnlyList<OfferDto>? _offers;
    private OfferSort _sort = OfferSort.Price;
    private Guid _loadedTenderId;

    [Parameter, EditorRequired] public Guid TenderId { get; set; }
    [Parameter] public bool CanAward { get; set; }
    [Parameter] public bool AwardDisabled { get; set; }
    [Parameter] public EventCallback<OfferDto> OnAward { get; set; }

    // Runs twice when the page is prerendered: once for the HTML, once in the circuit.
    // Subscribing is safe because both instances are disposed.
    protected override void OnInitialized() => notifier.Changed += OnTenderChanged;

    // Runs after every parent render. Load only when the ID is really different.
    protected override async Task OnParametersSetAsync()
    {
        if (TenderId == _loadedTenderId)
            return;
        _loadedTenderId = TenderId;
        _offers = null;
        await ReloadAsync();
    }

    private Task ReloadAsync() => LoadAsync(
        (actor, ct) => offerService.ListAsync(actor, TenderId, _sort, ct),
        offers => _offers = offers);

    // Called from another user's thread. InvokeAsync moves the work to this component's own context, and
    // StateHasChanged is needed because no Blazor event handler started it.
    private void OnTenderChanged(Guid tenderId) => _ = InvokeAsync(async () =>
    {
        if (tenderId != TenderId)
            return;
        await ReloadAsync();
        StateHasChanged();
    });

    protected override void OnDispose() => notifier.Changed -= OnTenderChanged;
}
