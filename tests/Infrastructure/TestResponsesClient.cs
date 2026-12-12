using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;

namespace SchoolHelpdesk.Tests.Infrastructure;

// Keep the SDK's request and response mapping, replacing only its HTTP transport.
internal sealed class TestResponsesClient : HttpMessageHandler
{
  private static readonly HttpClient Blocked = new(new OfflineHandler());
  private readonly HttpClient http;
  private readonly Queue<string> replies;
  private readonly HttpStatusCode status;

  public int RequestCount { get; private set; }

  public JsonElement Request { get; private set; }

  public TestResponsesClient(string reply, HttpStatusCode status = HttpStatusCode.OK, params string[] subsequentReplies)
  {
    replies = new([reply, .. subsequentReplies]);
    this.status = status;
    http = new HttpClient(this, disposeHandler: false);
    Configure(http);
  }

  private static void Configure(HttpClient client) => AIService.Configure("https://model.invalid", "test-model", "test-key",
    new() { Transport = new HttpClientPipelineTransport(client) });

  internal static void BlockRequests() => Configure(Blocked);

  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
  {
    RequestCount++;
    if (request.Method != HttpMethod.Post || request.RequestUri.AbsoluteUri != "https://model.invalid/openai/v1/responses" || !replies.TryDequeue(out var reply))
      throw SchoolState.Unexpected($"Unexpected model operation: {request.Method} {request.RequestUri.AbsolutePath}");
    Request = await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    if (status != HttpStatusCode.OK)
      return new(status) { Content = JsonContent.Create(new { error = new { message = "Model request rejected", type = "invalid_request_error" } }) };

    return new(status)
    {
      Content = JsonContent.Create(new
      {
        id = "resp_test",
        @object = "response",
        created_at = 1_700_000_000,
        status = "completed",
        model = "test-model",
        output = reply is null ? [] : new[]
        {
          new
          {
            id = "msg_test", type = "message", role = "assistant", status = "completed",
            content = new[] { new { type = "output_text", text = reply, annotations = Array.Empty<object>() } }
          }
        }
      })
    };
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
    {
      BlockRequests();
      http.Dispose();
      if (replies.Count > 0) SchoolState.ReportUnexpected($"{replies.Count} scripted model replies were never requested.");
    }
    base.Dispose(disposing);
  }
}
