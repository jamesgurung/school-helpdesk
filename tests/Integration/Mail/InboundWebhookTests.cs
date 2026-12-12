using System.Net;
using System.Text.Json;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Mail;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Mail")]
public class InboundWebhookTests(AppFactory factory)
{
  [Theory]
  [InlineData(TestMailbox.InboundKey, true)]
  [InlineData("incorrect", false)]
  public async Task PostInbound_AnonymousPostmarkMessage_ProcessesOnlyWithMatchingQueryKey(string key, bool accepted)
  {
    _ = new TestStorage();
    using var mail = new TestMailbox();
    using var ai = accepted ? new TestResponsesClient("Term dates") : null;
    var parent = new Parent { Email = InboundMessage.ParentAddress, Name = "Sam Green", Children = [new() { Id = 21 }] };
    School.Instance.ParentsByEmail = new[] { parent }.ToLookup(p => p.Email);
    var message = InboundMessage.Create();
    using var client = factory.CreateClient();

    using var response = await client.PostAsJsonAsync($"/inbound?auth={key}", message, JsonSerializerOptions.Default, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var tickets = await TableService.GetAllTicketsAsync();
    if (accepted)
    {
      Assert.Equal(parent.Email, Assert.Single(tickets).ParentEmail);
      Assert.Equal(message.TextBody, Assert.Single(await BlobService.GetMessagesAsync(1)).Content);
      Assert.Equal(TestMailbox.ExpectedRecipient(parent.Email), Assert.Single(mail.Messages).GetProperty("To").GetString());
    }
    else
    {
      Assert.Empty(tickets);
      Assert.Empty(mail.Messages);
    }
  }
}
