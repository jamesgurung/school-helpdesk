using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using SchoolHelpdesk.Pages;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Tickets;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Tickets")]
public class TicketCreationTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  private static JsonObject Request() => new()
  {
    ["assigneeEmail"] = Owner, ["assigneeName"] = "Name from form", ["parentEmail"] = ParentEmail,
    ["parentName"] = ParentName, ["parentRelationship"] = "Carer", ["studentId"] = 10,
    ["title"] = new string('A', 40), ["message"] = "  I need some help.  "
  };

  [Theory]
  [InlineData("assigneeEmail", "", "Assignee email and name are required.")]
  [InlineData("assigneeName", "", "Assignee email and name are required.")]
  [InlineData("assigneeEmail", "missing@example.test", "Assignee email does not match any staff member.")]
  [InlineData("parentEmail", "", "Parent email, name, and relationship are required.")]
  [InlineData("parentRelationship", "", "Parent email, name, and relationship are required.")]
  [InlineData("parentName", "", "Parent email, name, and relationship are required.")]
  [InlineData("parentName", "Missing parent", "Parent does not exist.")]
  [InlineData("title", "", "Ticket title is required and must be 40 characters or less.")]
  [InlineData("title", "12345678901234567890123456789012345678901", "Ticket title is required and must be 40 characters or less.")]
  [InlineData("message", null, "Initial message is required.")]
  [InlineData("message", " ", "Initial message is required.")]
  [InlineData("message", " #close", "Message content cannot start with a hash (#).")]
  public async Task Create_InvalidField_ReturnsValidationError(string field, string value, string error)
  {
    var body = Request();
    body[field] = value;
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Dispatcher);

    using var response = await client.PostAsJsonAsync("/api/tickets", body, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(error, await response.Content.ReadFromJsonAsync<string>(Cancellation));
    Assert.Empty(await TableService.GetAllTicketsAsync());
  }

  [Theory]
  [InlineData(null, false, "Student first name, last name, and tutor group are required.")]
  [InlineData(999, false, "Student does not match any child of the parent.")]
  [InlineData(10, true, "Cannot create a closed ticket.")]
  public async Task Create_InvalidStudentOrStatus_ReturnsValidationError(int? studentId, bool closed, string error)
  {
    var body = Request();
    body["studentId"] = studentId;
    body["isClosed"] = closed;
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Dispatcher);

    using var response = await client.PostAsJsonAsync("/api/tickets", body, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(error, await response.Content.ReadFromJsonAsync<string>(Cancellation));
  }

  [Fact]
  public async Task Create_OrdinaryStaff_ReturnsForbidden()
  {
    using var client = await factory.SignedInWithTokenAsync(Owner);
    using var response = await client.PostAsJsonAsync("/api/tickets", Request(), Cancellation);

    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    Assert.Empty(await TableService.GetAllTicketsAsync());
  }

  [Fact]
  public async Task Create_WhitespaceOnlyTitle_ReturnsBadRequest()
  {
    using var mail = new TestMailbox();
    var body = Request();
    body["title"] = "   ";
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Dispatcher);
    using var response = await client.PostAsJsonAsync("/api/tickets", body, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Empty(mail.Messages);
    Assert.Empty(await TableService.GetAllTicketsAsync());
  }

  [Theory]
  [InlineData(true, Owner, 1)]
  [InlineData(true, "TEACHER@EXAMPLE.TEST", 1)]
  [InlineData(false, Other, 2)]
  public async Task Create_ValidRequest_CreatesTicketAndNotifiesRecipients(bool useId, string assignee, int emailCount)
  {
    using var mail = new TestMailbox();
    var body = Request();
    body["assigneeEmail"] = assignee;
    if (!useId)
    {
      body["studentId"] = null;
      body["studentFirstName"] = "ash";
      body["studentLastName"] = "lane";
      body["tutorGroup"] = "7a";
    }
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Dispatcher);

    using var response = await client.PostAsJsonAsync("/api/tickets", body, Cancellation);

    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    var ticket = await response.Content.ReadFromJsonAsync<TicketEntity>(Cancellation);
    Assert.Equal(10, ticket.StudentId);
    Assert.Equal("Ash", ticket.StudentFirstName);
    Assert.Equal("Mother", ticket.ParentRelationship);
    var staff = School.Instance.StaffByEmail[assignee];
    Assert.Equal(staff.Name, ticket.AssigneeName);
    Assert.Equal(staff.Email, ticket.PartitionKey);
    var id = int.Parse(ticket.RowKey);
    var saved = await TableService.GetTicketAsync(staff.Email, id);
    Assert.Equal(new string('A', 40), saved.Title);
    Assert.Equal(string.Equals(assignee, Owner, StringComparison.OrdinalIgnoreCase), saved.SelfAssignedAtCreation);
    Assert.Collection(await BlobService.GetMessagesAsync(id),
      initial => Assert.Equal("I need some help.", initial.Content),
      assignment =>
      {
        Assert.True(assignment.IsPrivate);
        Assert.Equal($"#assign {ticket.AssigneeName}", assignment.Content);
      });
    Assert.Equal(emailCount, mail.Messages.Count);

    using var assignedClient = factory.SignedIn(staff.Email);
    var visible = await assignedClient.GetFromJsonAsync<TicketEntity[]>("/api/tickets", Cancellation);
    Assert.Equal(ticket.RowKey, Assert.Single(visible).RowKey);
    var conversation = await assignedClient.GetFromJsonAsync<Message[]>($"/api/tickets/{id}", Cancellation);
    Assert.Equal("I need some help.", conversation[0].Content);
  }

  [Theory]
  [InlineData(Owner, Other, 0)]
  [InlineData(Other, Owner, 1)]
  public async Task Create_ReassignedAndClosed_OnlyInitialSelfAssignmentExcludesTicketFromStats(
    string initialAssignee, string finalAssignee, int expectedCount)
  {
    using var mail = new TestMailbox();
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Dispatcher, AuthConstants.Manager, AuthConstants.Administrator);
    var body = Request();
    body["assigneeEmail"] = initialAssignee;
    using var created = await client.PostAsJsonAsync("/api/tickets", body, Cancellation);
    created.EnsureSuccessStatusCode();

    using var moved = await client.PutAsJsonAsync("/api/tickets/1/assignee",
      new { assigneeEmail = initialAssignee, newAssigneeEmail = finalAssignee }, Cancellation);
    moved.EnsureSuccessStatusCode();
    using var closed = await client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = finalAssignee, isClosed = true }, Cancellation);
    closed.EnsureSuccessStatusCode();
    var atClosure = await TableService.GetTicketAsync(finalAssignee, 1);
    Assert.Equal(expectedCount == 1, atClosure.TimeToFirstResponse.HasValue);
    using var recalculated = await client.GetAsync("/api/recalculatestats", Cancellation);
    recalculated.EnsureSuccessStatusCode();

    Assert.Equal(initialAssignee == Owner ? 2 : 3, mail.Messages.Count);
    var saved = await TableService.GetTicketAsync(finalAssignee, 1);
    Assert.Equal(initialAssignee == Owner, saved.SelfAssignedAtCreation);
    Assert.Equal(atClosure.TimeToFirstResponse, saved.TimeToFirstResponse);
    Assert.Equal(atClosure.AverageAssigneeResponseTime, saved.AverageAssigneeResponseTime);
    var model = new StatsModel(new FakeTimeProvider(saved.LastUpdated));
    await model.OnGetAsync();
    Assert.Equal(expectedCount, model.Weeks.Sum(week => week.TicketsClosed));
    Assert.Equal(expectedCount, model.Parents.Sum(parent => parent.Count));
  }
}
