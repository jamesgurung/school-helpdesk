using System.Net;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Suggestions;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Suggestions")]
public class SuggestReplyTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  [Theory]
  [InlineData(Owner, "", true, "Response guidance is required.")]
  [InlineData(Owner, "Give advice", false, "Ticket must be associated with a student.")]
  [InlineData(Owner, "Give advice", true, "Ticket must have at least one message.")]
  public async Task Suggest_MissingPrerequisite_ReturnsValidationError(string assignee, string guidance, bool hasStudent, string expected)
  {
    scenario.Storage.SeedTicket(1, new TicketEntity { PartitionKey = assignee, StudentFirstName = hasStudent ? "Ash" : null });
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Owner);
    using var response = await client.PostAsJsonAsync("/api/tickets/1/suggest", new { assigneeEmail = assignee, guidance }, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(expected, await response.Content.ReadFromJsonAsync<string>(Cancellation));
  }

  [Fact]
  public async Task Suggest_AnotherAssigneesTicket_ReturnsForbidden()
  {
    scenario.SeedTicket();
    using var client = await factory.SignedInWithTokenAsync(Other);
    using var response = await client.PostAsJsonAsync("/api/tickets/1/suggest", new { assigneeEmail = Owner, guidance = "Give advice" }, Cancellation);
    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
  }

  [Fact]
  public async Task Suggest_ManagerWithGuidance_ReturnsGeneratedDraft()
  {
    using var ai = new TestResponsesClient("Please bring the homework to class.");
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1, new Message { Timestamp = Opened, Content = "When is homework due?" });
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);

    using var response = await client.PostAsJsonAsync("/api/tickets/1/suggest", new { assigneeEmail = Owner, guidance = "Bring it to class" }, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("Please bring the homework to class.", await response.Content.ReadFromJsonAsync<string>(Cancellation));
    Assert.Single(await BlobService.GetMessagesAsync(1));
  }
}
