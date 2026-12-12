using System.Net;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Conversations;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Conversations")]
public class ConversationTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  [Theory]
  [InlineData(null, null, null, null, "Request must be a form.")]
  [InlineData("maybe", Owner, "Text", null, "Must specify whether the message is private.")]
  [InlineData("true", "", "Text", null, "Assignee email is required.")]
  [InlineData("true", Owner, " ", null, "Message content is required.")]
  [InlineData("true", Owner, "#assign", null, "Message content cannot start with a hash (#).")]
  [InlineData("true", Owner, "Text", "file.exe", "Invalid file type.")]
  public async Task AddMessage_InvalidForm_ReturnsValidationError(string visibility, string assignee, string content, string attachment, string error)
  {
    using var client = await factory.SignedInWithTokenAsync(Owner);
    using var form = new MultipartFormDataContent();
    if (visibility != null)
    {
      form.Add(new StringContent(visibility), "isPrivate");
      form.Add(new StringContent(assignee), "assigneeEmail");
      form.Add(new StringContent(content), "content");
      if (attachment != null)
        form.Add(new ByteArrayContent([1]), "files", attachment);
    }
    using var response = await client.PostAsync("/api/tickets/1/message", visibility == null ? null : form, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(error, await response.Content.ReadFromJsonAsync<string>(Cancellation));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AddMessage_WithAttachment_PersistsMessageAndNotifiesOnlyForPublicReplies(bool isPrivate)
  {
    using var mail = new TestMailbox();
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Owner);
    using var form = new MultipartFormDataContent
    {
      { new StringContent(isPrivate.ToString()), "isPrivate" },
      { new StringContent(Owner), "assigneeEmail" },
      { new StringContent("Here are the notes."), "content" },
      { new ByteArrayContent("Class notes"u8.ToArray()), "files", "notes.txt" }
    };

    using var response = await client.PostAsync("/api/tickets/1/message", form, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var added = await response.Content.ReadFromJsonAsync<Message>(Cancellation);
    var saved = Assert.Single(await BlobService.GetMessagesAsync(1));
    Assert.Equal(isPrivate ? "Here are the notes." : "Dear Ms Lane\n\nHere are the notes.\n\nBest wishes\n\nMr Reed", saved.Content);
    Assert.Equal(saved.Content, added.Content);
    Assert.Equal(isPrivate, saved.IsPrivate);
    Assert.Equal("Mr J Reed", saved.AuthorName);
    var file = Assert.Single(added.Attachments);
    Assert.Equal("notes.txt", file.FileName);
    Assert.Contains("sig=", new Uri(file.Url).Query);
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    Assert.Equal(added.Timestamp, ticket.LastUpdated);
    Assert.Equal(isPrivate ? Opened : (DateTime?)null, ticket.WaitingSince);
    Assert.Equal(isPrivate ? 0 : 1, mail.Messages.Count);
  }

  [Fact]
  public async Task AddMessage_ManagerLeavesNoteOnAnotherTicket_PreservesWaitingTimeWithoutEmail()
  {
    using var mail = new TestMailbox();
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);
    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
    {
      ["isPrivate"] = "true", ["assigneeEmail"] = Owner, ["content"] = "Called home"
    });

    using var response = await client.PostAsync("/api/tickets/1/message", form, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var note = Assert.Single(await BlobService.GetMessagesAsync(1));
    Assert.Equal("Ms L West", note.AuthorName);
    Assert.Equal("Called home", note.Content);
    Assert.True(note.IsPrivate);
    Assert.Null(note.Attachments);
    Assert.Equal(Opened, (await TableService.GetTicketAsync(Owner, 1)).WaitingSince);
    Assert.Empty(mail.Messages);
  }

  [Theory]
  [InlineData(Owner, null, ParentName, "Mr J Reed", HttpStatusCode.BadRequest)]
  [InlineData(Owner, "Sam", null, "Mr J Reed", HttpStatusCode.BadRequest)]
  [InlineData(Owner, "Sam", ParentName, null, HttpStatusCode.BadRequest)]
  [InlineData(Other, null, null, null, HttpStatusCode.Forbidden)]
  public async Task AddMessage_IncompleteTicket_RequiresOwnershipAndFamilyDetails(string email, string student, string parent, string assignee, HttpStatusCode expected)
  {
    scenario.Storage.SeedTicket(1, new TicketEntity
    {
      PartitionKey = Owner, StudentFirstName = student, ParentName = parent, AssigneeName = assignee
    });
    using var client = await factory.SignedInWithTokenAsync(email);
    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
    {
      ["isPrivate"] = "true", ["assigneeEmail"] = Owner, ["content"] = "Note"
    });

    using var response = await client.PostAsync("/api/tickets/1/message", form, Cancellation);

    Assert.Equal(expected, response.StatusCode);
    if (expected == HttpStatusCode.BadRequest)
      Assert.Equal("Ticket must have a student, parent, and assignee before adding a message.", await response.Content.ReadFromJsonAsync<string>(Cancellation));
  }
}
