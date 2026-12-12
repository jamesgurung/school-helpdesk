using PostmarkDotNet.Webhooks;

namespace SchoolHelpdesk.Tests.Infrastructure;

public static class InboundMessage
{
  public const string ParentAddress = "parent@example.test";

  public static PostmarkInboundWebhookMessage Create() => new()
  {
    From = ParentAddress,
    Subject = "School enquiry",
    TextBody = "Could you confirm the date?",
    Headers =
    [
      new() { Name = "Received-SPF", Value = "pass" },
      new() { Name = "X-Spam-Tests", Value = "DKIM_VALID_AU" }
    ]
  };
}
