namespace SchoolHelpdesk.Tests.Infrastructure;

internal sealed class OfflineHandler : HttpMessageHandler
{
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
    throw SchoolState.Unexpected($"Unexpected external request: {request.Method} {request.RequestUri.GetLeftPart(UriPartial.Path)}");
}
