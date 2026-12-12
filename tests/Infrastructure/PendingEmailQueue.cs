using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;

namespace SchoolHelpdesk.Tests.Infrastructure;

internal sealed class PendingEmailQueue : QueueClient
{
  private readonly Queue<QueueMessage> visible = new();
  private readonly Dictionary<string, string> pending = [];
  public int ReceiveCount { get; private set; }
  public IEnumerable<string> PendingIds => pending.Keys;

  public PendingEmailQueue() => StaticField.Set(typeof(QueueService), "emailsClient", this);

  public void Enqueue(string id, string message)
  {
    var receipt = $"receipt-{id}";
    pending.Add(id, receipt);
    visible.Enqueue(QueuesModelFactory.QueueMessage(id, receipt, BinaryData.FromString(message), 1));
  }

  public override Task<Response<QueueMessage[]>> ReceiveMessagesAsync(int? maxMessages, TimeSpan? visibilityTimeout, CancellationToken cancellationToken)
  {
    ReceiveCount++;
    var messages = visible.Take(maxMessages ?? 1).ToArray();
    foreach (var _ in messages) visible.Dequeue();
    return Task.FromResult(Response.FromValue(messages, new StorageResponse(200)));
  }

  public override Task<Response> DeleteMessageAsync(string messageId, string popReceipt, CancellationToken cancellationToken)
  {
    if (!pending.TryGetValue(messageId, out var receipt) || receipt != popReceipt)
      throw SchoolState.Unexpected($"Invalid queue deletion: {messageId}");
    pending.Remove(messageId);
    return Task.FromResult<Response>(new StorageResponse(204));
  }
}
