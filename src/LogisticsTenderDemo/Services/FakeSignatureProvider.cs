using LogisticsTenderDemo.Core;

namespace LogisticsTenderDemo.Services;

/// <summary>
/// SIMULATION. Accepts every request, signs nothing and makes no network call. The result is delivered
/// later through the demo buttons, because real providers also answer asynchronously.
/// </summary>
public sealed class FakeSignatureProvider(ILogger<FakeSignatureProvider> logger) : ISignatureProvider
{
    public Task SubmitAsync(SignatureRequest request, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Simulated provider accepted request {RequestId} for contract {ContractId}", request.RequestId, request.ContractId);
        return Task.CompletedTask;
    }
}
