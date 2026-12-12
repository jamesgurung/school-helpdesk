using System.Collections.Concurrent;
using System.Reflection;
using PostmarkDotNet;
using Xunit.v3;

namespace SchoolHelpdesk.Tests.Infrastructure;

[CollectionDefinition("School state")]
public class SchoolStateCollection : ICollectionFixture<SchoolState>, ICollectionFixture<BrowserFixture> { }

// The legacy services configure process-wide clients at startup. The collection serialises only their
// consumers. Save before xUnit runs field initialisers and restore even when construction or a test fails.
public sealed class SchoolState : INotifyTestLifecycle
{
  private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
  private static readonly Type[] Services =
    [typeof(TableService), typeof(BlobService), typeof(QueueService), typeof(BackupService), typeof(EmailService), typeof(AIService)];
  private static readonly FieldInfo[] Fields = [.. Services.SelectMany(service => service.GetFields(PrivateStatic))
    .Where(field => !field.IsInitOnly && !field.IsLiteral)];
  private static readonly ConcurrentDictionary<int, TicketCacheItem> Cache =
    (ConcurrentDictionary<int, TicketCacheItem>)typeof(TableService).GetField("LastUpdatedCache", PrivateStatic).GetValue(null);
  private static readonly ConcurrentQueue<string> UnexpectedCalls = new();
  private School school;
  private Func<ISimpleHttpClient> mailFactory;
  private object[] values;
  private KeyValuePair<int, TicketCacheItem>[] previousCache;

  public void OnTestStarting(IXunitTest test)
  {
    values = [.. Fields.Select(field => field.GetValue(null))];
    previousCache = [.. Cache];
    school = School.Instance;
    mailFactory = PostmarkClientBase.ClientFactory;
    UnexpectedCalls.Clear();
    try
    {
      TestResponsesClient.BlockRequests();
      EmailService.Configure("test-token", TestMailbox.InboundKey, TestMailbox.ExpectedRecipient(null));
      PostmarkClientBase.ClientFactory = () => throw Unexpected("Postmark request without a TestMailbox");
    }
    catch
    {
      Restore();
      throw;
    }
  }

  internal static void ReportUnexpected(string operation) => UnexpectedCalls.Enqueue(operation);

  internal static InvalidOperationException Unexpected(string operation)
  {
    ReportUnexpected(operation);
    return new InvalidOperationException(operation);
  }

  private void Restore()
  {
    PostmarkClientBase.ClientFactory = mailFactory;
    School.Instance = school;
    Cache.Clear();
    foreach (var entry in previousCache) Cache[entry.Key] = entry.Value;
    for (var i = 0; i < Fields.Length; i++) Fields[i].SetValue(null, values[i]);
  }

  public void OnTestFinished(IXunitTest test)
  {
    Restore();
    // Notification and AI errors can be swallowed by the application.
    if (!UnexpectedCalls.IsEmpty) Assert.Fail(string.Join(Environment.NewLine, UnexpectedCalls));
  }
}
