using System.Net;
using Azure;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Tickets;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Tickets")]
public class TicketEditTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  [Theory]
  [InlineData("assignee")]
  [InlineData("student")]
  [InlineData("parent")]
  [InlineData("title")]
  public async Task Edit_OrdinaryStaff_ReturnsForbidden(string field)
  {
    using var client = await factory.SignedInWithTokenAsync(Owner);
    using var response = await client.PutAsJsonAsync($"/api/tickets/1/{field}", new { assigneeEmail = Owner }, Cancellation);
    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
  }

  [Theory]
  [InlineData("assignee", "assigneeEmail", " ", "Assignee email is required.")]
  [InlineData("parent", "assigneeEmail", " ", "Assignee email is required.")]
  [InlineData("student", "assigneeEmail", " ", "Assignee email is required.")]
  [InlineData("assignee", "newAssigneeEmail", null, "New assignee email is required.")]
  [InlineData("assignee", "newAssigneeEmail", "", "New assignee email is required.")]
  [InlineData("assignee", "newAssigneeEmail", " TEACHER@EXAMPLE.TEST ", "New assignee email cannot be the same as the current assignee email.")]
  [InlineData("assignee", "newAssigneeEmail", "missing@example.test", "New assignee email does not match any staff member.")]
  [InlineData("parent", "newParentName", " ", "New parent information is required.")]
  [InlineData("parent", "newParentName", "Unknown", "New parent does not exist.")]
  [InlineData("student", "studentFirst", "", "Student information is required.")]
  [InlineData("title", "newTitle", " ", "Ticket title is required.")]
  [InlineData("title", "newTitle", "12345678901234567890123456789012345678901", "Ticket title must be 40 characters or less.")]
  public async Task Edit_InvalidValue_ReturnsValidationError(string endpoint, string field, string value, string error)
  {
    scenario.SeedTicket();
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Manager);
    using var response = await client.PutAsJsonAsync($"/api/tickets/1/{endpoint}",
      new Dictionary<string, string> { ["assigneeEmail"] = Owner, [field] = value }, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(error, await response.Content.ReadFromJsonAsync<string>(Cancellation));
  }

  [Fact]
  public async Task Rename_FortyCharacterTitle_PersistsNewTitle()
  {
    scenario.SeedTicket();
    var title = new string('z', 40);
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);
    using var response = await client.PutAsJsonAsync("/api/tickets/1/title", new { assigneeEmail = Owner, newTitle = title }, Cancellation);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    Assert.Equal(title, (await TableService.GetTicketAsync(Owner, 1)).Title);
  }

  [Fact]
  public async Task Reassign_KnownStaff_TransfersTicketAndWritesPrivateAuditMessage()
  {
    using var mail = new TestMailbox();
    const string directoryEmail = "Colleague@Example.Test";
    School.Instance.StaffByEmail[Other].Email = directoryEmail;
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Manager);
    using var response = await client.PutAsJsonAsync("/api/tickets/1/assignee", new { assigneeEmail = Owner, newAssigneeEmail = Other }, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var moved = await TableService.GetTicketAsync(directoryEmail, 1);
    Assert.Equal(moved.LastUpdated, await response.Content.ReadFromJsonAsync<DateTime>(Cancellation));
    Assert.False(await TableService.TicketExistsAsync(Owner, 1));
    using var assignedClient = factory.SignedIn(directoryEmail);
    var visible = await assignedClient.GetFromJsonAsync<TicketEntity[]>("/api/tickets", Cancellation);
    Assert.Equal(moved.RowKey, Assert.Single(visible).RowKey);
    var audit = Assert.Single(await assignedClient.GetFromJsonAsync<Message[]>("/api/tickets/1", Cancellation));
    Assert.True(audit.IsPrivate);
    Assert.Equal($"#assign {School.Instance.StaffByEmail[Other].Name}", audit.Content);
    Assert.Single(mail.Messages);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Reassign_ManagerTakesTicket_OnlyNotifiesPreviousOwnerOfOpenTicket(bool closed)
  {
    using var mail = new TestMailbox();
    scenario.Storage.SeedTicket(1, new() { PartitionKey = Owner, IsClosed = closed });
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/assignee", new { assigneeEmail = Owner, newAssigneeEmail = Other }, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(closed, (await TableService.GetTicketAsync(Other, 1)).IsClosed);
    if (closed)
      Assert.Empty(mail.Messages);
    else
      Assert.Equal(TestMailbox.ExpectedRecipient(Owner), Assert.Single(mail.Messages).GetProperty("To").GetString());
  }

  [Fact]
  public async Task Reassign_ManagerTakesTicketWithMixedCaseEmail_AvoidsSelfNotification()
  {
    using var mail = new TestMailbox();
    scenario.Storage.SeedTicket(1, new() { PartitionKey = "unassigned" });
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/assignee",
      new { assigneeEmail = "unassigned", newAssigneeEmail = Other.ToUpperInvariant() }, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(Other, (await TableService.GetTicketAsync(1)).PartitionKey);
    Assert.Empty(mail.Messages);
  }

  [Fact]
  public async Task ChangeStudent_ParentRemovedFromDirectory_PreservesStudent()
  {
    scenario.SeedTicket();
    School.Instance.ParentsByEmail = Array.Empty<Parent>().ToLookup(p => p.Email);
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/student", new { assigneeEmail = Owner, studentId = 11 }, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Parent associated with this ticket does not exist.", await response.Content.ReadFromJsonAsync<string>(Cancellation));
    Assert.Equal(10, (await TableService.GetTicketAsync(1)).StudentId);
  }

  [Theory]
  [InlineData(11, null, null, null, HttpStatusCode.NoContent)]
  [InlineData(null, "sam", "lane", null, HttpStatusCode.NoContent)]
  [InlineData(null, "sam", "lane", "1B", HttpStatusCode.BadRequest)]
  [InlineData(555, null, null, null, HttpStatusCode.BadRequest)]
  public async Task ChangeStudent_SelectedChild_UpdatesOnlyForMatchingFamilyMember(int? studentId, string first, string last,
    string group, HttpStatusCode expected)
  {
    scenario.SeedTicket();
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);
    using var response = await client.PutAsJsonAsync("/api/tickets/1/student", new
    {
      assigneeEmail = Owner, studentId, studentFirst = first, studentLast = last, studentTutorGroup = group
    }, Cancellation);

    Assert.Equal(expected, response.StatusCode);
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    Assert.Equal(expected == HttpStatusCode.NoContent ? 11 : 10, ticket.StudentId);
    Assert.Equal("Mother", ticket.ParentRelationship);
  }

  [Theory]
  [InlineData(10, null, null)]
  [InlineData(11, 11, "Father")]
  public async Task ChangeParent_SharedEmail_PreservesOnlyMatchingStudent(int oldStudentId, int? newStudentId, string relationship)
  {
    scenario.SeedTicket(studentId: oldStudentId);
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);
    using var response = await client.PutAsJsonAsync("/api/tickets/1/parent", new { assigneeEmail = Owner, newParentName = "Mr B Lane" }, Cancellation);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    Assert.Equal("Mr B Lane", ticket.ParentName);
    Assert.Equal("01234 567890", ticket.ParentPhone);
    Assert.Equal(newStudentId, ticket.StudentId);
    Assert.Equal(relationship, ticket.ParentRelationship);
  }

  [Theory]
  [InlineData("8a", "Sam", "Father")]
  [InlineData("7a", null, null)]
  public async Task ChangeParent_StudentWithoutId_RequiresMatchingNameAndTutorGroup(string group, string expectedName, string relationship)
  {
    scenario.Storage.SeedTicket(1, new()
    {
      PartitionKey = Owner, ParentEmail = ParentEmail, ParentName = ParentName, ParentRelationship = "Mother",
      StudentFirstName = "sam", StudentLastName = "lane", TutorGroup = group
    });
    using var client = await factory.SignedInWithTokenAsync(Other, AuthConstants.Manager);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/parent", new { assigneeEmail = Owner, newParentName = "Mr B Lane" }, Cancellation);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    var saved = await TableService.GetTicketAsync(1);
    Assert.Equal("Mr B Lane", saved.ParentName);
    Assert.Equal(expectedName, saved.StudentFirstName, ignoreCase: true);
    Assert.Equal(relationship, saved.ParentRelationship);
  }

  [Fact]
  public async Task ChangeStatus_ClosingAfterInternalNote_PersistsSameMetricsAsRecalculation()
  {
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1,
      new Message { Timestamp = Opened, Content = "When is the trip?", Attachments = [new() { FileName = "Trip.pdf", Url = "trip.pdf" }] },
      new Message { Timestamp = Opened.AddMinutes(2), IsEmployee = true, IsPrivate = true, Content = "#assign Mr J Reed" },
      new Message { Timestamp = Opened.AddMinutes(5), IsEmployee = true, IsPrivate = true, AuthorName = "Mr J Reed", Content = "Called parent" });
    using var client = await factory.SignedInWithTokenAsync(Owner, AuthConstants.Administrator);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = Owner, isClosed = true }, Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var closed = await TableService.GetTicketAsync(Owner, 1);
    Assert.True(closed.IsClosed);
    Assert.False(closed.SelfAssignedAtCreation);
    Assert.NotNull(closed.TimeToFirstResponse);
    Assert.Equal(180, closed.AverageAssigneeResponseTime);
    var marker = (await BlobService.GetMessagesAsync(1))[^1];
    Assert.Equal("#close", marker.Content);
    Assert.DoesNotContain("sig=", scenario.Storage.GetBlob("messages", "000001.json"), StringComparison.Ordinal);
    Assert.Equal(marker.Timestamp, closed.LastUpdated);
    Assert.Equal(closed.LastUpdated, await response.Content.ReadFromJsonAsync<DateTime>(Cancellation));
    Assert.Equal(closed.LastUpdated, await TableService.GetTicketCacheItemAsync(1, Owner));
    using var recalculated = await client.GetAsync("/api/recalculatestats", Cancellation);
    recalculated.EnsureSuccessStatusCode();
    var saved = await TableService.GetTicketAsync(Owner, 1);
    Assert.Equal(closed.TimeToFirstResponse, saved.TimeToFirstResponse);
    Assert.Equal(closed.AverageAssigneeResponseTime, saved.AverageAssigneeResponseTime);
  }

  [Fact]
  public async Task ChangeStatus_MissingConversation_LeavesTicketOpenAndTimestampUnchanged()
  {
    scenario.SeedTicket();
    using var client = await factory.SignedInWithTokenAsync(Owner);

    var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
      client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = Owner, isClosed = true }, Cancellation));

    Assert.Equal(404, error.Status);
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    Assert.False(ticket.IsClosed);
    Assert.Equal(Opened, ticket.LastUpdated);
    Assert.Equal(Opened, await TableService.GetTicketCacheItemAsync(1, Owner));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ChangeStatus_ConcurrentTitleEdit_PreservesNewerTicketWithoutRecordingTransition(bool close)
  {
    var ticket = new TicketEntity { PartitionKey = Owner, IsClosed = !close, LastUpdated = Opened, Title = "Original" };
    scenario.Storage.SeedTicket(1, ticket);
    await BlobService.CreateConversationAsync(1, new Message { Timestamp = Opened, Content = "Question" });
    using var client = await factory.SignedInWithTokenAsync(Owner);
    scenario.Storage.BeforeNextTicketUpdate(() =>
    {
      ticket.Title = "Updated title";
      scenario.Storage.SeedTicket(1, ticket, hydrateCache: false);
    });

    var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
      client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = Owner, isClosed = close }, Cancellation));

    Assert.Equal(412, error.Status);
    var saved = await TableService.GetTicketAsync(Owner, 1);
    Assert.Equal("Updated title", saved.Title);
    Assert.Equal(!close, saved.IsClosed);
    Assert.Equal(Opened, await TableService.GetTicketCacheItemAsync(1, Owner));
    Assert.Equal("Question", Assert.Single(await BlobService.GetMessagesAsync(1)).Content);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ChangeStatus_RequestedStatusAlreadySet_PreservesLastUpdatedAndHistory(bool closed)
  {
    scenario.Storage.SeedTicket(1, new() { PartitionKey = Owner, LastUpdated = Opened, IsClosed = closed });
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Owner);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = Owner, isClosed = closed }, Cancellation);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    Assert.Equal(Opened, (await TableService.GetTicketAsync(Owner, 1)).LastUpdated);
    Assert.Equal(Opened, await TableService.GetTicketCacheItemAsync(1, Owner));
    Assert.Empty(await BlobService.GetMessagesAsync(1));
  }

  [Fact]
  public async Task ChangeStatus_AssigneeClosesThenReopens_RecordsOnlyTransitions()
  {
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1);
    using var client = await factory.SignedInWithTokenAsync(Owner);
    var close = new { assigneeEmail = Owner, isClosed = true };
    using var closed = await client.PutAsJsonAsync("/api/tickets/1/status", close, Cancellation);
    Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
    Assert.True((await TableService.GetTicketAsync(Owner, 1)).IsClosed);
    using var duplicate = await client.PutAsJsonAsync("/api/tickets/1/status", close, Cancellation);
    Assert.Equal(HttpStatusCode.NoContent, duplicate.StatusCode);
    using var reopened = await client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = Owner, isClosed = false }, Cancellation);

    Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
    Assert.False((await TableService.GetTicketAsync(Owner, 1)).IsClosed);
    var history = await BlobService.GetMessagesAsync(1);
    Assert.Equal(["#close", "#reopen"], history.Select(m => m.Content));
    Assert.All(history, m => Assert.True(m.IsPrivate));
  }
}
