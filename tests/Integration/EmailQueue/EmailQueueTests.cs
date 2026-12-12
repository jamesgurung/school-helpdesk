using System.Text.Json;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.EmailQueue;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "EmailQueue")]
public class EmailQueueTests
{
  private readonly PendingEmailQueue queue = new();

  [Fact]
  public async Task ProcessPendingEmails_EmptyQueue_StopsAfterFirstReceive()
  {
    await QueueService.ProcessPendingEmailsAsync();

    Assert.Equal(1, queue.ReceiveCount);
  }

  [Theory]
  [InlineData("assigned", "New Ticket")]
  [InlineData("Unassigned", "Ticket Reassigned")]
  [InlineData("REMINDER", "Ticket Reminder")]
  [InlineData("NotifyNew", "Ticket Received")]
  [InlineData("Updated", "Response Received")]
  public async Task ProcessPendingEmails_KnownAction_SendsStaffNotificationAndAcknowledgesMessage(string action, string subject)
  {
    _ = new TestStorage();
    using var mailbox = new TestMailbox();
    var email = new PendingEmail
    {
      Id = 32, Title = "Trip details", StaffFirstName = "Robin", StaffEmail = "robin@example.test",
      StudentFirstName = "Jess", StudentLastName = "Green", TutorGroup = "9B", TicketUpdateAction = action
    };
    queue.Enqueue("first", JsonSerializer.Serialize(email, JsonSerializerOptions.Web));

    await QueueService.ProcessPendingEmailsAsync();

    var message = Assert.Single(mailbox.Messages);
    Assert.Equal(TestMailbox.ExpectedRecipient("robin@example.test"), message.GetProperty("To").GetString());
    Assert.Equal($"{subject} - Jess Green 9B", message.GetProperty("Subject").GetString());
    Assert.Contains("Ticket #32", message.GetProperty("TextBody").GetString());
    Assert.Contains("Trip details", message.GetProperty("TextBody").GetString());
    Assert.Empty(queue.PendingIds);
    Assert.Equal(2, queue.ReceiveCount);
  }

  [Theory]
  [InlineData("invalid JSON", typeof(JsonException))]
  [InlineData("""{"ticketUpdateAction":"999"}""", typeof(ArgumentOutOfRangeException))]
  [InlineData("""{"ticketUpdateAction":"unsupported"}""", typeof(InvalidOperationException))]
  public async Task ProcessPendingEmails_InvalidMessage_LeavesMessageForRetry(string payload, Type error)
  {
    queue.Enqueue("bad-message", payload);
    var failure = await Record.ExceptionAsync(QueueService.ProcessPendingEmailsAsync);

    Assert.IsType(error, failure, exactMatch: false);
    Assert.Equal(["bad-message"], queue.PendingIds);
    Assert.Equal(1, queue.ReceiveCount);
  }

  [Fact]
  public async Task ProcessPendingEmails_MailTransportFails_LeavesUnsentMessagesForRetry()
  {
    _ = new TestStorage();
    using var mailbox = new TestMailbox { RejectRequests = true };
    var email = """{"id":32,"title":"Trip details","staffEmail":"robin@example.test","ticketUpdateAction":"Assigned"}""";
    queue.Enqueue("first", email);
    queue.Enqueue("second", email);

    var failure = await Record.ExceptionAsync(QueueService.ProcessPendingEmailsAsync);

    Assert.NotNull(failure);
    Assert.Single(mailbox.Messages);
    Assert.Equal(["first", "second"], queue.PendingIds);
  }
}
