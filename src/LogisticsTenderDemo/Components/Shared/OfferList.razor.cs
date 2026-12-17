using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Components;

namespace LogisticsTenderDemo.Components.Shared;

public partial class OfferList(IOfferService offerService, TenderChangeNotifier notifier) : AppComponent
{
    private IReadOnlyList<OfferDto>? _offers;
    private OfferSort _sort = OfferSort.Price;
    private Guid _loadedTenderId;
    private int _loadNumber;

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

    private async Task ReloadAsync()
    {
        var loadNumber = ++_loadNumber;
        await LoadAsync(async (actor, ct) =>
        {
            var offers = await offerService.ListAsync(actor, TenderId, _sort, ct);
            if (loadNumber == _loadNumber) // Ignore a slow answer for an older request.
                _offers = offers;
        });
    }

    // Called from another user's thread. InvokeAsync moves the work to this component's own context.
    private void OnTenderChanged(Guid tenderId)
    {
        if (tenderId != TenderId)
            return;
        _ = InvokeAsync(async () =>
        {
            await ReloadAsync();
            StateHasChanged(); // Needed here: no Blazor event handler started this work.
        });
    }

    protected override void OnDispose() => notifier.Changed -= OnTenderChanged;
}
