using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Time.Testing;
using SchoolHelpdesk.Pages;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.TicketLists;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "TicketLists")]
[Trait("Infrastructure", "InProcess")]
public class TicketsModelTests
{
  public static TheoryData<bool, bool, int, int[]> RoleWindows => new()
  {
    { false, false, 90, [2, 3] },
    { false, true, 90, [2, 3] },
    { true, true, 14, [1, 3] }
  };

  [Theory]
  [MemberData(nameof(RoleWindows))]
  public async Task OnGet_RoleAndTicketAge_ReturnsVisibleTicketsNewestFirst(bool manager, bool dispatcher, int window, int[] expected)
  {
    const string email = "alex@example.test";
    var store = new TestStorage();
    var clock = new FakeTimeProvider(AppFactory.Now);
    var today = clock.GetLocalNow().Date;
    store.SeedTicket(1, new() { PartitionKey = "other@example.test", LastUpdated = today.AddDays(-1), IsClosed = true });
    store.SeedTicket(2, new() { PartitionKey = email, LastUpdated = today.AddDays(-30), IsClosed = true });
    store.SeedTicket(3, new() { PartitionKey = email, LastUpdated = today.AddDays(-300), IsClosed = false });
    store.SeedTicket(4, new() { PartitionKey = email, LastUpdated = today.AddDays(-365), IsClosed = true });
    var identity = new ClaimsIdentity("Test");
    identity.AddClaim(new(ClaimTypes.Name, email));
    if (manager) identity.AddClaim(new(ClaimTypes.Role, AuthConstants.Manager));
    if (dispatcher) identity.AddClaim(new(ClaimTypes.Role, AuthConstants.Dispatcher));
    var model = new TicketsModel(clock)
    {
      PageContext = new PageContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } }
    };

    await model.OnGetAsync();

    Assert.Equal(expected.Select(id => id.ToRowKey()), model.Tickets.Select(ticket => ticket.RowKey));
    Assert.Equal(manager, model.IsManager);
    Assert.Equal(dispatcher, model.IsDispatcher);
    Assert.Equal(today.AddDays(-window), model.RecentTicketsAfter);
    Assert.Equal(DateTimeKind.Local, model.RecentTicketsAfter.Kind);
  }
}
