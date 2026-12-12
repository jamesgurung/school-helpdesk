using System.Net;
using System.Text.Json;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Tickets;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Tickets")]
public class TicketLookupTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ListAndSearch_StaffOrManager_ReturnsOnlyVisibleTicketsAndRelatedPeople(bool manager)
  {
    scenario.SeedTicket();
    scenario.SeedTicket(2, Other, 11);
    School.Instance.StaffByEmail["temporary@example.test"] = new() { Name = "Temporary" };
    School.Instance.ParentsByEmail[ParentEmail].First().Children.Add(new() { FirstName = "Unlinked" });
    using var client = factory.SignedIn(Owner, manager ? [AuthConstants.Manager] : []);

    var list = await client.GetFromJsonAsync<TicketEntity[]>("/api/tickets", Cancellation);
    var search = await client.GetFromJsonAsync<JsonElement>("/api/tickets/search", Cancellation);

    string[] expectedKeys = manager ? ["000001", "000002"] : ["000001"];
    Assert.Equal(expectedKeys, list.Select(t => t.RowKey).Order());
    Assert.Equal(expectedKeys, search.GetProperty("tickets").EnumerateArray().Select(t => t.GetProperty("id").GetString()).Order());
    int[] studentIds = manager ? [10, 11] : [10];
    Assert.Equal(studentIds, search.GetProperty("students").EnumerateArray().Select(s => s.GetProperty("id").GetInt32()).Order());
    int[] staffIds = manager ? [1, 2] : [1];
    Assert.Equal(staffIds, search.GetProperty("staff").EnumerateArray().Select(s => s.GetProperty("id").GetInt32()).Order());
  }

  [Theory]
  [InlineData(Owner, false, HttpStatusCode.OK)]
  [InlineData(Other, true, HttpStatusCode.OK)]
  [InlineData(Other, false, HttpStatusCode.Forbidden)]
  public async Task ReadConversation_StaffOrManager_EnforcesTicketVisibility(string email, bool manager, HttpStatusCode expected)
  {
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1, new Message { Content = "Homework question", Timestamp = Opened });
    using var client = factory.SignedIn(email, manager ? [AuthConstants.Manager] : []);

    using var response = await client.GetAsync("/api/tickets/1", Cancellation);

    Assert.Equal(expected, response.StatusCode);
    if (expected == HttpStatusCode.OK)
      Assert.Equal("Homework question", Assert.Single(await response.Content.ReadFromJsonAsync<Message[]>(Cancellation)).Content);
  }

  [Theory]
  [InlineData(Owner, false, 1, HttpStatusCode.OK)]
  [InlineData(Other, true, 1, HttpStatusCode.OK)]
  [InlineData(Other, false, 1, HttpStatusCode.NotFound)]
  [InlineData(Owner, true, 999, HttpStatusCode.NotFound)]
  public async Task LastUpdated_RequestedTicket_ReturnsTimestampOnlyWhenVisible(string email, bool manager, int id, HttpStatusCode expected)
  {
    scenario.SeedTicket();
    using var client = factory.SignedIn(email, manager ? [AuthConstants.Manager] : []);

    using var response = await client.GetAsync($"/api/tickets/{id}/lastupdated", Cancellation);

    Assert.Equal(expected, response.StatusCode);
    if (expected == HttpStatusCode.OK)
      Assert.Equal(Opened, await response.Content.ReadFromJsonAsync<DateTime>(Cancellation));
  }

  [Fact]
  public async Task ChangeStatus_OtherAssignee_ReturnsForbiddenAndPreservesOpenTicket()
  {
    scenario.SeedTicket();
    using var client = await factory.SignedInWithTokenAsync(Other);

    using var response = await client.PutAsJsonAsync("/api/tickets/1/status", new { assigneeEmail = Owner, isClosed = true }, Cancellation);

    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    Assert.False((await TableService.GetTicketAsync(Owner, 1)).IsClosed);
  }
}
