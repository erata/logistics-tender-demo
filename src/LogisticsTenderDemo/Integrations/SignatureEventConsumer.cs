using System.Text.Json;
using Azure.Messaging.ServiceBus;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Services;

namespace LogisticsTenderDemo.Integrations;

/// <summary>
/// Receives provider events from Azure Service Bus and applies them with the same idempotent method as the
/// direct path. A message is completed only after the database commit. The outcome decides what happens next:
/// <list type="bullet">
/// <item>applied or duplicate: complete</item>
/// <item>rule violation (no matching request, malformed body): dead-letter at once, a retry cannot help</item>
/// <item>anything else, including a concurrency conflict: abandon, so Service Bus delivers it again and moves it
/// to the dead-letter queue after MaxDeliveryCount attempts</item>
/// </list>
/// </summary>
public sealed class SignatureEventConsumer(
    ServiceBusClient client,
    string queueName,
    IServiceScopeFactory scopes,
    WorkflowMetrics metrics,
    ILogger<SignatureEventConsumer> logger) : BackgroundService
{
    private ServiceBusProcessor? _processor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _processor = client.CreateProcessor(queueName, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            // Several deliveries at once, so a duplicate can really arrive in parallel with its original.
            MaxConcurrentCalls = 4
        });
        _processor.ProcessMessageAsync += ProcessAsync;
        _processor.ProcessErrorAsync += args =>
        {
            logger.LogWarning(args.Exception, "Service Bus error in {Source} for {Entity}", args.ErrorSource, args.EntityPath);
            return Task.CompletedTask;
        };
        // Connection problems at startup do not throw: the processor keeps retrying and reports them above.
        await _processor.StartProcessingAsync(stoppingToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_processor is not null)
        {
            await _processor.StopProcessingAsync(cancellationToken);
            await _processor.DisposeAsync();
        }
        await base.StopAsync(cancellationToken);
    }

    private async Task ProcessAsync(ProcessMessageEventArgs args)
    {
        var message = args.Message;
        SignatureEvent? e;
        try
        {
            e = message.Body.ToObjectFromJson<SignatureEvent>(SignatureEventQueue.Json);
        }
        catch (JsonException)
        {
            e = null;
        }
        if (e is null || string.IsNullOrEmpty(e.EventId) || string.IsNullOrEmpty(e.RequestId))
        {
            await DeadLetterAsync(args, "MalformedEvent", "The message body is not a signature event.");
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ContractService>()
                .HandleSignatureEventAsync(e, args.CancellationToken);
            await args.CompleteMessageAsync(message, args.CancellationToken);
            Count(result == SignatureEventResult.Duplicate ? "duplicate" : "applied");
            logger.LogInformation("Signature event {EventId} from Service Bus: {Result} (delivery {DeliveryCount})",
                e.EventId, result, message.DeliveryCount);
        }
        catch (RuleViolationException ex)
        {
            await DeadLetterAsync(args, "RuleViolation", ex.Message);
        }
        catch (Exception ex) when (!args.CancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Signature event {EventId} failed on delivery {DeliveryCount}. Service Bus will retry it.",
                e.EventId, message.DeliveryCount);
            await args.AbandonMessageAsync(message, cancellationToken: args.CancellationToken);
            Count("retried");
        }
    }

    private async Task DeadLetterAsync(ProcessMessageEventArgs args, string reason, string description)
    {
        logger.LogWarning("Message {MessageId} moved to the dead-letter queue: {Reason}", args.Message.MessageId, reason);
        await args.DeadLetterMessageAsync(args.Message, reason, description, args.CancellationToken);
        Count("dead_lettered");
    }

    private void Count(string result) =>
        metrics.SignatureQueueMessages.Add(1, new KeyValuePair<string, object?>("message.result", result));
}
