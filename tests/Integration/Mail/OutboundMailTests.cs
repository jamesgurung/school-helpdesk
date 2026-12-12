using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Mail;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Mail")]
[Trait("Infrastructure", "InProcess")]
public sealed class OutboundMailTests : IDisposable
{
  private readonly TestMailbox mail = new();

  public OutboundMailTests()
  {
    School.Instance = new()
    {
      SchoolName = "Example School",
      AppWebsite = "school.example.test",
      HelpdeskEmail = "helpdesk@school.example.test",
      HtmlEmailTemplate = "<html><body><h1>Example School</h1>{{BODY}}</body></html>",
      TextEmailTemplate = "Example School\n{{BODY}}"
    };
  }

  public void Dispose() => mail.Dispose();

  [Theory]
  [InlineData(null, null, "Thank you for contacting us. We've received your enquiry")]
  [InlineData("Robin Dean", "Mr Green", "Dear Mr Green\n\nThank you for contacting us. Robin Dean has created a helpdesk ticket for you.")]
  public async Task SendTicketCreatedEmailAsync_CreationSource_PersonalisesAcknowledgement(string creator, string salutation, string expected)
  {
    await EmailService.SendTicketCreatedEmailAsync(InboundMessage.ParentAddress, 12, "Term dates", creator, salutation);

    var message = Assert.Single(mail.Messages);
    Assert.Equal(TestMailbox.ExpectedRecipient(InboundMessage.ParentAddress), message.GetProperty("To").GetString());
    Assert.Equal("[Ticket #12] Term dates", message.GetProperty("Subject").GetString());
    Assert.Equal(EmailTag.Parent, message.GetProperty("Tag").GetString());
    Assert.Contains(expected, message.GetProperty("TextBody").GetString());
  }

  [Fact]
  public async Task SendParentReplyAsync_StaffResponse_SendsEncodedReplyAndTicketReference()
  {
    var ticket = new TicketEntity { Title = "Term dates", ParentEmail = InboundMessage.ParentAddress };
    var reply = new Message { AuthorName = "Robin", Content = "We meet in <room A>." };

    await EmailService.SendParentReplyAsync(12, ticket, reply, []);

    var message = Assert.Single(mail.Messages);
    Assert.Equal("[Ticket #12] Term dates", message.GetProperty("Subject").GetString());
    Assert.Equal(EmailTag.Parent, message.GetProperty("Tag").GetString());
    Assert.Equal(TestMailbox.ExpectedRecipient(ticket.ParentEmail), message.GetProperty("To").GetString());
    var body = message.GetProperty("HtmlBody").GetString();
    Assert.Contains("Example School", body);
    Assert.Contains("Your enquiry received a response from Robin", body);
    Assert.Contains("We meet in &lt;room A&gt;.", body);
  }
}
