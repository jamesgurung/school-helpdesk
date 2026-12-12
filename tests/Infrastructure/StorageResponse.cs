using Azure;
using Azure.Core;

namespace SchoolHelpdesk.Tests.Infrastructure;

internal sealed class StorageResponse(int status, ETag? etag = null) : Response
{
  public override int Status => status;
  public override string ReasonPhrase => status.ToString();
  public override Stream ContentStream { get; set; }
  public override string ClientRequestId { get; set; }
  public override void Dispose() => ContentStream?.Dispose();

  protected override bool ContainsHeader(string name) => etag.HasValue && name.Equals("ETag", StringComparison.OrdinalIgnoreCase);

  protected override bool TryGetHeader(string name, out string value)
  {
    value = ContainsHeader(name) ? etag.Value.ToString() : null;
    return value is not null;
  }

  protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
  {
    var found = TryGetHeader(name, out var value);
    values = found ? [value] : [];
    return found;
  }

  protected override IEnumerable<HttpHeader> EnumerateHeaders() => etag.HasValue ? [new("ETag", etag.Value.ToString())] : [];
}
