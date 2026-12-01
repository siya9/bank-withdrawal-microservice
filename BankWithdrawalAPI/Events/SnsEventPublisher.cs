using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Bank.Withdrawals.Options;
using Microsoft.Extensions.Options;

namespace Bank.Withdrawals.Events;

public sealed class SnsEventPublisher(IAmazonSimpleNotificationService sns, IOptions<EventPublishingOptions> options)
    : IEventPublisher
{
    private readonly EventPublishingOptions _options = options.Value;

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        var request = new PublishRequest
        {
            TopicArn = _options.TopicArn,
            Message = message.Payload,
            // Lets SQS subscribers filter by event type without parsing the body.
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                ["eventType"] = new() { DataType = "String", StringValue = message.EventType }
            }
        };

        if (_options.FifoTopic)
        {
            request.MessageGroupId = message.AggregateId;                  // ordered per account
            request.MessageDeduplicationId = message.EventId.ToString();  // SNS drops duplicates
        }

        // Throws on failure; the SDK already retries transient errors with backoff.
        await sns.PublishAsync(request, ct);
    }
}
