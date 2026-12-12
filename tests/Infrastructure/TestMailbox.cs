using System.Net;
using System.Text;
using System.Text.Json;
using PostmarkDotNet;

namespace SchoolHelpdesk.Tests.Infrastructure;

public sealed class TestMailbox : ISimpleHttpClient, IDisposable
{
  public const string InboundKey = "test-inbound-key";

  private readonly Func<ISimpleHttpClient> originalFactory = PostmarkClientBase.ClientFactory;
  public List<JsonElement> Messages { get; } = [];
  public bool RejectRequests { get; set; }

  public static string ExpectedRecipient(string recipient) =>
#if DEBUG
    "debug@example.test";
#else
    recipient;
#endif

  public TestMailbox() => PostmarkClientBase.ClientFactory = () => this;

  public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
  {
    if (request.Method != HttpMethod.Post || request.RequestUri.AbsolutePath != "/email")
      throw SchoolState.Unexpected($"Unexpected mail operation: {request.Method} {request.RequestUri.AbsolutePath}");
    using var payload = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
    lock (Messages) Messages.Add(payload.RootElement.Clone());
    if (RejectRequests) throw new HttpRequestException("Test mail transport is unavailable.");
    return new(HttpStatusCode.OK)
    {
      Content = new StringContent("""{"ErrorCode":0,"Message":"OK","MessageID":"11111111-1111-1111-1111-111111111111"}""", Encoding.UTF8, "application/json")
    };
  }

  public void Dispose() => PostmarkClientBase.ClientFactory = originalFactory;
}
