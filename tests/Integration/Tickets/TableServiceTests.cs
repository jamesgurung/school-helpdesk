using System.Net;
using Azure;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Microsoft.AspNetCore.WebUtilities;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Tickets;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Tickets")]
[Trait("Infrastructure", "InProcess")]
public class TableServiceTests
{
  private const string Owner = "owner@example.test";
  private const string Other = "other@example.test";
  private static readonly DateTime Cutoff = new(2025, 1, 9, 9, 0, 0, DateTimeKind.Utc);
  private readonly TestStorage storage = new();
  private static readonly string[] AllTicketIds = ["000003", "000004", "000001"];

  [Fact]
  public async Task CreateTicket_ExistingNonconsecutiveIds_StoresNextIdAndInitialWaitingTime()
  {
    storage.SeedTicket(17, new() { PartitionKey = Other });
    storage.SeedTicket(3, new() { PartitionKey = Owner });

    var id = await TableService.CreateTicketAsync(new() { PartitionKey = Owner, Title = "New enquiry" });
    var saved = await TableService.GetTicketAsync(Owner, id);

    Assert.Equal(18, id);
    Assert.Equal("000018", saved.RowKey);
    Assert.Equal("New enquiry", saved.Title);
    Assert.NotEqual(default, saved.Created);
    Assert.Equal(saved.Created, saved.WaitingSince);
    Assert.Equal(saved.Created, saved.LastUpdated);
    Assert.True(await TableService.TicketExistsAsync(Owner, id));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ListTickets_AtCutoff_ReturnsOpenAndStrictlyNewerClosedTicketsInOrder(bool byOwner)
  {
    storage.SeedTicket(1, new() { PartitionKey = Owner, LastUpdated = Cutoff.AddDays(-1) });
    storage.SeedTicket(2, new() { PartitionKey = Owner, LastUpdated = Cutoff, IsClosed = true });
    storage.SeedTicket(3, new() { PartitionKey = Owner, LastUpdated = Cutoff.AddTicks(1), IsClosed = true });
    storage.SeedTicket(4, new() { PartitionKey = Other, LastUpdated = Cutoff });

    var tickets = byOwner ? await TableService.GetTicketsByAssigneeAsync(Owner, Cutoff) : await TableService.GetAllTicketsAsync(Cutoff);

    Assert.Equal(byOwner ? ["000003", "000001"] : AllTicketIds, tickets.Select(t => t.RowKey));
  }

  [Fact]
  public async Task ListTickets_EscapedAssigneeAndContinuation_UsesServerFilterOnEveryPage()
  {
    // The in-memory table evaluates LINQ locally. Check the SDK's OData and continuation handling too.
    using var pages = new TicketPages();
    using var http = new HttpClient(pages);
    var client = new TableClient(new Uri("https://storage.invalid/tickets"),
      new TableClientOptions { Transport = new HttpClientTransport(http) });
    StaticField.Set(typeof(TableService), "ticketsClient", client);

    var tickets = await TableService.GetTicketsByAssigneeAsync("o'brien@example.test");

    Assert.Equal(["000001", "000002"], tickets.Select(ticket => ticket.RowKey));
    Assert.Equal(2, pages.Requests.Count);
    Assert.All(pages.Requests, uri =>
    {
      Assert.Equal("/tickets()", uri.AbsolutePath);
      Assert.Equal("PartitionKey eq 'o''brien@example.test'", QueryHelpers.ParseQuery(uri.Query)["$filter"].ToString());
    });
    Assert.DoesNotContain("NextPartitionKey", pages.Requests[0].Query);
    var next = QueryHelpers.ParseQuery(pages.Requests[1].Query);
    Assert.Equal("partition+1", next["NextPartitionKey"].ToString());
    Assert.Equal("row/2", next["NextRowKey"].ToString());
  }

  private sealed class TicketPages : HttpMessageHandler
  {
    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      if (request.Method != HttpMethod.Get || Requests.Count >= 2)
        throw SchoolState.Unexpected($"Unexpected table request: {request.Method} {request.RequestUri}");
      Requests.Add(request.RequestUri);
      var row = new { PartitionKey = "o'brien@example.test", RowKey = Requests.Count.ToRowKey() };
      var response = new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = JsonContent.Create(new { value = new[] { row } }, options: System.Text.Json.JsonSerializerOptions.Default)
      };
      if (Requests.Count == 1)
      {
        response.Headers.Add("x-ms-continuation-NextPartitionKey", "partition+1");
        response.Headers.Add("x-ms-continuation-NextRowKey", "row/2");
      }
      return Task.FromResult(response);
    }
  }

  [Fact]
  public async Task GetTicketCacheItem_UncachedTicket_OnlyExposesTimestampToCurrentOwnerAndManagers()
  {
    storage.SeedTicket(4, new() { PartitionKey = Owner, LastUpdated = Cutoff }, hydrateCache: false);

    Assert.Null(await TableService.GetTicketCacheItemAsync(4, Other));
    Assert.Equal(Cutoff, await TableService.GetTicketCacheItemAsync(4, Owner));
    Assert.Equal(Cutoff, await TableService.GetTicketCacheItemAsync(4, null));
  }

  [Theory]
  [InlineData(17)]
  [InlineData(null)]
  public async Task ChangeTicketStudent_SameChildByIdOrNameAndGroup_PreservesVersion(int? id)
  {
    storage.SeedTicket(4, new()
    {
      PartitionKey = Owner, StudentId = id, StudentFirstName = "Sam", StudentLastName = "Lane", TutorGroup = "7A"
    });
    var ticket = await TableService.GetTicketAsync(4);
    var version = ticket.ETag;

    await TableService.ChangeTicketStudentAsync(ticket, new() { Id = id, FirstName = "sam", LastName = "LANE", TutorGroup = "7a" });

    Assert.Equal(version, (await TableService.GetTicketAsync(4)).ETag);
  }

  [Fact]
  public async Task ReassignTicket_DestinationConflict_PreservesBothCopiesAndOwnerVisibility()
  {
    storage.SeedTicket(4, new() { PartitionKey = Owner, Title = "Original", LastUpdated = Cutoff });
    storage.SeedTicket(4, new() { PartitionKey = Other, Title = "Conflict" }, hydrateCache: false);

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => TableService.ReassignTicketAsync(Owner, 4, Other, "Mrs May", 13));

    Assert.Equal(409, error.Status);
    Assert.Equal("Original", (await TableService.GetTicketAsync(Owner, 4)).Title);
    Assert.Equal("Conflict", (await TableService.GetTicketAsync(Other, 4)).Title);
    Assert.Equal(Cutoff, await TableService.GetTicketCacheItemAsync(4, Owner));
    Assert.Null(await TableService.GetTicketAsync(4));
  }

  [Fact]
  public async Task ReassignTicket_ExistingOwner_MovesEntityAndTransfersCacheVisibility()
  {
    storage.SeedTicket(4, new() { PartitionKey = Owner, Title = "Bus timetable", AverageAssigneeResponseTime = 7 });

    await TableService.ReassignTicketAsync(Owner, 4, Other, "Mrs May", 13);

    var ticket = await TableService.GetTicketAsync(4);
    Assert.Equal(Other, ticket.PartitionKey);
    Assert.Equal(13, ticket.AssigneeId);
    Assert.Equal("Mrs May", ticket.AssigneeName);
    Assert.Equal("Bus timetable", ticket.Title);
    Assert.Null(ticket.AverageAssigneeResponseTime);
    Assert.False(await TableService.TicketExistsAsync(Owner, 4));
    Assert.Null(await TableService.GetTicketCacheItemAsync(4, Owner));
    Assert.Equal(ticket.LastUpdated, await TableService.GetTicketCacheItemAsync(4, Other));
  }

  [Fact]
  public async Task ReassignTicket_SameOwner_RejectsChangeAndPreservesTicket()
  {
    storage.SeedTicket(1, new() { PartitionKey = Owner, LastUpdated = Cutoff, AssigneeName = "Original" });

    await Assert.ThrowsAsync<ArgumentException>(() => TableService.ReassignTicketAsync(Owner, 1, Owner, "Changed", 88));

    Assert.Equal("Original", (await TableService.GetTicketAsync(1)).AssigneeName);
    Assert.Equal(Cutoff, await TableService.GetTicketCacheItemAsync(1, Owner));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task UpdateForNewParentMessage_ClosedTicket_ReopensAndPreservesEarliestWait(bool alreadyWaiting)
  {
    storage.SeedTicket(1, new() { PartitionKey = Owner, IsClosed = true, WaitingSince = alreadyWaiting ? Cutoff : null });
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    var received = Cutoff.AddDays(2);

    await TableService.UpdateForNewParentMessageAsync(ticket, received);

    var saved = await TableService.GetTicketAsync(1);
    Assert.False(saved.IsClosed);
    Assert.Equal(alreadyWaiting ? Cutoff : received, saved.WaitingSince);
    Assert.Equal(received, saved.LastUpdated);
    Assert.Equal(received, await TableService.GetTicketCacheItemAsync(1, Owner));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task SetLastUpdated_EmployeeMessage_StoresTimingAndRequestedWaitingState(bool cancelWaiting)
  {
    storage.SeedTicket(1, new() { PartitionKey = Owner, WaitingSince = Cutoff });
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    var posted = Cutoff.AddMinutes(12);

    await TableService.SetLastUpdatedAsync(ticket, posted, cancelWaiting, 720, 360);

    var saved = await TableService.GetTicketAsync(1);
    Assert.Equal(cancelWaiting ? (DateTime?)null : Cutoff, saved.WaitingSince);
    Assert.Equal(720, saved.TimeToFirstResponse);
    Assert.Equal(360, saved.AverageAssigneeResponseTime);
    Assert.Equal(posted, await TableService.GetTicketCacheItemAsync(1, Owner));
  }

  [Fact]
  public async Task ChangeTicketParent_StaleEntity_PropagatesConflictAndPreservesNewerVersion()
  {
    storage.SeedTicket(6, new() { PartitionKey = Owner, ParentName = "Original" });
    var stale = await TableService.GetTicketAsync(Owner, 6);
    await TableService.RenameTicketAsync(Owner, 6, "Updated title");

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => TableService.ChangeTicketParentAsync(stale, new() { Name = "Replacement" }, "Carer"));

    Assert.Equal(412, error.Status);
    var saved = await TableService.GetTicketAsync(6);
    Assert.Equal("Original", saved.ParentName);
    Assert.Equal("Updated title", saved.Title);
  }
}
