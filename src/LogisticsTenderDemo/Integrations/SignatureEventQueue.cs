using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Messaging.ServiceBus;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Services;

namespace LogisticsTenderDemo.Integrations;

/// <summary>
/// Sends provider events to an Azure Service Bus queue, as a real signature provider's webhook receiver would.
/// The queue delivers at least once, so the consumer can see the same event twice: exactly the case that
/// <see cref="ContractService.HandleSignatureEventAsync"/> is built for.
/// </summary>
public sealed class SignatureEventQueue(ServiceBusClient client, string queueName) : IAsyncDisposable
{
    public const string DefaultQueue = "signature-events";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ServiceBusSender _sender = client.CreateSender(queueName);

    public async Task SendAsync(SignatureEvent e, CancellationToken ct)
    {
        var message = new ServiceBusMessage(BinaryData.FromObjectAsJson(e, Json))
        {
            // The provider's event ID. Service Bus could drop repeats with duplicate detection, but the
            // application must not rely on it: duplicates also arrive after a lock expires or a consumer crashes.
            MessageId = e.EventId,
            CorrelationId = e.RequestId,
            Subject = "signature-event",
            ContentType = "application/json"
        };
        await _sender.SendMessageAsync(message, ct);
    }

    public ValueTask DisposeAsync() => _sender.DisposeAsync();
}
