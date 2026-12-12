using System.Net;
using System.Text.Json;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Mail;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Mail")]
[Trait("Infrastructure", "InProcess")]
public sealed class InboundMailTests : IDisposable
{
  private readonly TestStorage storage = new();
  private readonly TestMailbox mail = new();
  private readonly Parent parent = new()
  {
    Email = InboundMessage.ParentAddress,
    Name = "Sam Green",
    Phone = "01234 567890",
    Children = [new() { Id = 21, FirstName = "Alex", LastName = "Green", TutorGroup = "7E", ParentRelationship = "Carer" }]
  };

  public InboundMailTests()
  {
    School.Instance.ParentsByEmail = new[] { parent }.ToLookup(p => p.Email, StringComparer.OrdinalIgnoreCase);
    School.Instance.HelpdeskEmail = "helpdesk@school.example.test";
    School.Instance.SchoolName = "Example School";
    School.Instance.HtmlEmailTemplate = "<html><body>{{BODY}}</body></html>";
    School.Instance.TextEmailTemplate = "{{BODY}}";
  }

  public void Dispose() => mail.Dispose();

  [Theory]
  [InlineData("wrong-key", "pass", null, "School enquiry", "Message")]
  [InlineData(TestMailbox.InboundKey, "fail", null, "School enquiry", "Message")]
  [InlineData(TestMailbox.InboundKey, "pass", "auto-generated", "School enquiry", "Message")]
  [InlineData(TestMailbox.InboundKey, "pass", null, "AUTOMATIC REPLY: School enquiry", "Message")]
  [InlineData(TestMailbox.InboundKey, "pass", null, "School enquiry", " ")]
  public async Task ProcessInboundAsync_IneligibleMessage_CreatesNoTicketOrReply(string key, string relay, string autoSubmitted, string subject, string body)
  {
    var message = InboundMessage.Create();
    message.Headers[0].Value = relay;
    if (autoSubmitted is not null)
      message.Headers.Add(new() { Name = "auto-submitted", Value = autoSubmitted });
    message.Subject = subject;
    message.TextBody = body;

    await EmailService.ProcessInboundAsync(message, key);

    Assert.Empty(await TableService.GetAllTicketsAsync());
    Assert.Empty(mail.Messages);
  }

  [Theory]
  [InlineData("blocked@inbox.example.test")]
  [InlineData("someone@blocked.example.test")]
  [InlineData("someone@sub.blocked.example.test")]
  public async Task ProcessInboundAsync_BlockedUnknownSender_DropsMailSilently(string sender)
  {
    School.Instance.BlockedEmails = ["blocked@inbox.example.test"];
    School.Instance.BlockedDomains = ["blocked.example.test"];
    var message = InboundMessage.Create();
    message.From = sender;

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    Assert.Empty(await TableService.GetAllTicketsAsync());
    Assert.Empty(mail.Messages);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ProcessInboundAsync_UnregisteredSender_SendsThreadedRejection(bool staffSender)
  {
    var message = InboundMessage.Create();
    message.From = "visitor@other.example.test";
    message.Headers.Add(new() { Name = "Message-ID", Value = "<test-id@example.test>" });
    if (staffSender) School.Instance.StaffByEmail[message.From] = new() { Email = message.From };

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    Assert.Empty(await TableService.GetAllTicketsAsync());
    var rejection = Assert.Single(mail.Messages);
    Assert.Equal("Re: School enquiry", rejection.GetProperty("Subject").GetString());
    Assert.Equal(TestMailbox.ExpectedRecipient(message.From), rejection.GetProperty("To").GetString());
    Assert.Contains(staffSender ? "staff" : "primary email", rejection.GetProperty("TextBody").GetString());
    Assert.Contains(rejection.GetProperty("Headers").EnumerateArray(), h =>
      h.GetProperty("Name").GetString() == "In-Reply-To" && h.GetProperty("Value").GetString() == "<test-id@example.test>");
  }

  [Theory]
  [InlineData("sender@example.test", false)]
  [InlineData("sender@school.test", false)]
  [InlineData("sender@other.test", true)]
  public async Task ProcessInboundAsync_UnknownSenderWithManagerAlerts_OffersOnlyApplicableBlockActions(string sender, bool canBlockDomain)
  {
    var manager = "manager@school.example.test";
    var family = new Parent { Email = "adult@family.school.test" };
    School.Instance.ParentsByEmail = new[] { parent, family }.ToLookup(p => p.Email);
    School.Instance.NotifyFirstManager = true;
    School.Instance.Managers = [manager];
    School.Instance.StaffByEmail[manager] = new Staff { Email = manager };
    var message = InboundMessage.Create();
    message.From = sender;
    message.To = " school@example.test ";
    message.Cc = " copy@example.test ";

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    Assert.Equal(2, mail.Messages.Count);
    var alert = mail.Messages[1];
    Assert.Equal(TestMailbox.ExpectedRecipient(manager), alert.GetProperty("To").GetString());
    Assert.Equal(sender, alert.GetProperty("ReplyTo").GetString());
    var body = alert.GetProperty("HtmlBody").GetString();
    Assert.Contains("school@example.test", body);
    Assert.Contains("copy@example.test", body);
    Assert.Contains("Block user", body);
    Assert.Equal(canBlockDomain, body.Contains("Block domain", StringComparison.Ordinal));
  }

  [Theory]
  [InlineData(false, HttpStatusCode.OK, "Term dates")]
  [InlineData(true, HttpStatusCode.OK, "Term dates")]
  [InlineData(false, HttpStatusCode.BadRequest, "School enquiry")]
  public async Task ProcessInboundAsync_RegisteredParent_PersistsEnquiryAcrossProviderOutcomes(bool mailUnavailable, HttpStatusCode aiStatus, string expectedTitle)
  {
    using var ai = new TestResponsesClient("Term dates", aiStatus);
    mail.RejectRequests = mailUnavailable;
    School.Instance.BlockedDomains = ["example.test"];
    var message = InboundMessage.Create();
    message.Subject = " RE: School enquiry ";
    message.HtmlBody = "<p>Could you confirm the date?</p>";
    message.To = School.Instance.HelpdeskEmail;
    message.ToFull = [new() { Email = School.Instance.HelpdeskEmail }];
    message.Headers.Add(new() { Name = "Auto-Submitted", Value = "no" });
    message.Attachments = [new() { Name = "notice.pdf", Content = "AQI=", ContentLength = 2 }, new() { Name = "empty.pdf", Content = "", ContentLength = 0 }];

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    Assert.Equal(1, ai.RequestCount);
    var ticket = Assert.Single(await TableService.GetAllTicketsAsync());
    Assert.Equal("unassigned", ticket.PartitionKey);
    Assert.False(ticket.SelfAssignedAtCreation);
    Assert.Equal(expectedTitle, ticket.Title);
    Assert.Equal(parent.Name, ticket.ParentName);
    Assert.Equal(parent.Email, ticket.ParentEmail);
    Assert.Equal(21, ticket.StudentId);
    Assert.Equal("Carer", ticket.ParentRelationship);
    var posted = Assert.Single(await BlobService.GetMessagesAsync(int.Parse(ticket.RowKey)));
    Assert.Equal(message.TextBody, posted.Content);
    Assert.Equal("RE: School enquiry", posted.EmailSubject);
    Assert.Null(posted.EmailTo);
    Assert.Equal("notice.pdf", Assert.Single(posted.Attachments).FileName);
    var acknowledgement = Assert.Single(mail.Messages);
    Assert.Equal(TestMailbox.ExpectedRecipient(parent.Email), acknowledgement.GetProperty("To").GetString());
    Assert.Equal("[Ticket #1] School enquiry", acknowledgement.GetProperty("Subject").GetString());
  }

  [Fact]
  public async Task ProcessInboundAsync_AlertsEnabledWithoutManagers_CompletesAfterAcknowledgingParent()
  {
    School.Instance.NotifyFirstManager = true;
    School.Instance.Managers = [];
    using var ai = new TestResponsesClient("Term dates");

    await EmailService.ProcessInboundAsync(InboundMessage.Create(), TestMailbox.InboundKey);

    Assert.Equal("Term dates", Assert.Single(await TableService.GetAllTicketsAsync()).Title);
    Assert.Equal(TestMailbox.ExpectedRecipient(parent.Email), Assert.Single(mail.Messages).GetProperty("To").GetString());
  }

  [Theory]
  [InlineData(null)]
  [InlineData("former@example.test")]
  public async Task ProcessInboundAsync_ManagerUnavailable_SendsOnlySenderRejection(string manager)
  {
    School.Instance.NotifyFirstManager = true;
    School.Instance.Managers = manager is null ? [] : [manager];
    var message = InboundMessage.Create();
    message.From = "visitor@example.test";
    message.Subject = "Re: Enquiry";

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    var rejection = Assert.Single(mail.Messages);
    Assert.Equal(TestMailbox.ExpectedRecipient(message.From), rejection.GetProperty("To").GetString());
    Assert.Equal(message.Subject, rejection.GetProperty("Subject").GetString());
    Assert.Empty(await TableService.GetAllTicketsAsync());
  }

  [Theory]
  [InlineData("Sam Green", 21, "Carer")]
  [InlineData("Pat Green", 22, "Father")]
  [InlineData(null, null, null)]
  public async Task ProcessInboundAsync_SharedAddress_AssociatesOnlyTheInferredParentsChild(string inferred, int? studentId, string relationship)
  {
    var other = new Parent
    {
      Email = parent.Email, Name = "Pat Green",
      Children = [new() { Id = 22, FirstName = "Jo", LastName = "Green", TutorGroup = "8A", ParentRelationship = "Father" }]
    };
    School.Instance.ParentsByEmail = new[] { parent, other }.ToLookup(p => p.Email);
    using var ai = new TestResponsesClient(JsonSerializer.Serialize(new { parentName = inferred }), HttpStatusCode.OK, "Bus timetable");
    var message = InboundMessage.Create();
    message.Subject = " ";

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    var ticket = Assert.Single(await TableService.GetAllTicketsAsync());
    Assert.Equal(inferred, ticket.ParentName);
    Assert.Equal(studentId, ticket.StudentId);
    Assert.Equal(relationship, ticket.ParentRelationship);
    Assert.Equal("Bus timetable", ticket.Title);
    Assert.Equal(2, ai.RequestCount);
    Assert.Equal("[Ticket #1] Enquiry", Assert.Single(mail.Messages).GetProperty("Subject").GetString());
    var posted = Assert.Single(await BlobService.GetMessagesAsync(1));
    Assert.Equal("Parent/Carer", posted.AuthorName);
    Assert.Null(posted.EmailSubject);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ProcessInboundAsync_Siblings_PersistsSelectedChildAndTitleDespiteNotificationFailure(bool unavailable)
  {
    parent.Children.Add(new() { FirstName = "Robin", LastName = "Green", TutorGroup = "8A", ParentRelationship = "Mother" });
    const string manager = "manager@example.test";
    School.Instance.NotifyFirstManager = true;
    School.Instance.Managers = [manager];
    School.Instance.StaffByEmail[manager] = new() { Email = manager, FirstName = "Jo" };
    mail.RejectRequests = unavailable;
    using var ai = new TestResponsesClient("""{"studentName":"Robin Green 8A"}""", HttpStatusCode.OK, "School trip");
    var message = InboundMessage.Create();
    message.Subject = "FW: Please confirm arrangements for the school trip next week";

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    var ticket = Assert.Single(await TableService.GetAllTicketsAsync());
    Assert.Equal("Robin", ticket.StudentFirstName);
    Assert.Equal("8A", ticket.TutorGroup);
    Assert.Equal("Mother", ticket.ParentRelationship);
    Assert.Equal("School trip", ticket.Title);
    Assert.Equal(2, ai.RequestCount);
    Assert.Equal(2, mail.Messages.Count);
    Assert.Equal("[Ticket #1] Please confirm arrangements for the s...", mail.Messages[0].GetProperty("Subject").GetString());
    var alert = mail.Messages[1];
    Assert.Equal(TestMailbox.ExpectedRecipient(manager), alert.GetProperty("To").GetString());
    Assert.Equal("Ticket Received - Robin Green 8A", alert.GetProperty("Subject").GetString());
    Assert.Contains("School trip", alert.GetProperty("TextBody").GetString());
  }

  [Fact]
  public async Task ProcessInboundAsync_SharedChildWithDifferentRelationships_UsesSelectedParentsRelationship()
  {
    var other = new Parent
    {
      Email = parent.Email, Name = "Pat Green",
      Children = [new() { Id = 21, FirstName = "Alex", LastName = "Green", TutorGroup = "7E", ParentRelationship = "Father" }]
    };
    School.Instance.ParentsByEmail = new[] { parent, other }.ToLookup(p => p.Email);
    using var ai = new TestResponsesClient("""{"parentName":"Pat Green"}""", HttpStatusCode.OK, "School enquiry");

    await EmailService.ProcessInboundAsync(InboundMessage.Create(), TestMailbox.InboundKey);

    var ticket = Assert.Single(await TableService.GetAllTicketsAsync());
    Assert.Equal("Pat Green", ticket.ParentName);
    Assert.Equal("Father", ticket.ParentRelationship);
    Assert.Equal(21, ticket.StudentId);
    Assert.Equal(2, ai.RequestCount);
    Assert.Equal(TestMailbox.ExpectedRecipient(parent.Email), Assert.Single(mail.Messages).GetProperty("To").GetString());
  }

  [Fact]
  public async Task ProcessInboundAsync_OpenAssignedTicket_AppendsReplyAndNotifiesAssignee()
  {
    const string owner = "teacher@example.test";
    School.Instance.StaffByEmail[owner] = new() { Email = owner, FirstName = "Jo" };
    storage.SeedTicket(12, new() { PartitionKey = owner, ParentEmail = parent.Email });
    await BlobService.CreateConversationAsync(12);
    var message = InboundMessage.Create();
    message.Subject = "Re: [Ticket #12] School enquiry";
    message.Attachments = [new() { Name = "unsafe.exe", ContentLength = 1, Content = "AA==" }];

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    var reply = Assert.Single(await BlobService.GetMessagesAsync(12));
    Assert.Equal("Parent/Carer", reply.AuthorName);
    Assert.Null(reply.Attachments);
    Assert.Equal(reply.Timestamp, (await TableService.GetTicketAsync(12)).WaitingSince);
    var notification = Assert.Single(mail.Messages);
    Assert.Equal(TestMailbox.ExpectedRecipient(owner), notification.GetProperty("To").GetString());
    Assert.Equal("Response Received", notification.GetProperty("Subject").GetString());
  }

  [Fact]
  public async Task ProcessInboundAsync_ParentRepliesToClosedTicket_ReopensAndAppendsReply()
  {
    storage.SeedTicket(12, new() { PartitionKey = "unassigned", ParentEmail = parent.Email, ParentName = parent.Name, IsClosed = true });
    await BlobService.CreateConversationAsync(12, new Message { Content = "Original enquiry" });
    var message = InboundMessage.Create();
    message.Subject = "Re: [Ticket #12] School enquiry";
    message.StrippedTextReply = "Thank you";
    message.Cc = " copy@example.test ";

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    var ticket = await TableService.GetTicketAsync(12);
    Assert.False(ticket.IsClosed);
    Assert.Equal(ticket.LastUpdated, ticket.WaitingSince);
    var conversation = await BlobService.GetMessagesAsync(12);
    Assert.Collection(conversation,
      original => Assert.Equal("Original enquiry", original.Content),
      action =>
      {
        Assert.Equal("#reopen", action.Content);
        Assert.True(action.IsPrivate);
      },
      reply =>
      {
        Assert.Equal("Thank you", reply.Content);
        Assert.Equal(parent.Name, reply.AuthorName);
        Assert.False(reply.IsPrivate);
        Assert.Equal("copy@example.test", reply.EmailCc);
        Assert.Equal(ticket.LastUpdated, reply.Timestamp);
      });
    Assert.Empty(mail.Messages);
  }

  [Fact]
  public async Task ProcessInboundAsync_TicketBelongsToDifferentParent_RejectsReplyAndPreservesConversation()
  {
    storage.SeedTicket(12, new() { PartitionKey = "unassigned", ParentEmail = "other@example.test" });
    await BlobService.CreateConversationAsync(12, new Message { Content = "Original enquiry" });
    var message = InboundMessage.Create();
    message.Subject = "Re: [Ticket #12] School enquiry";

    await EmailService.ProcessInboundAsync(message, TestMailbox.InboundKey);

    Assert.Equal("Original enquiry", Assert.Single(await BlobService.GetMessagesAsync(12)).Content);
    Assert.Contains("not associated with your email address", Assert.Single(mail.Messages).GetProperty("TextBody").GetString());
  }
}
