using Microsoft.Playwright;
using SchoolHelpdesk.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace SchoolHelpdesk.Tests.Integration.Statistics;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Infrastructure", "Browser")]
[Trait("Feature", "Statistics")]
public sealed class StatsBrowserTests(BrowserFixture chromium) : IDisposable
{
  public void Dispose() => chromium.VerifyBrowserRequests();

  [Fact]
  public async Task Logout_ManagerViewingStatistics_EndsSessionAndReturnsToLogin()
  {
    _ = new TestStorage();
    await using var context = await chromium.CreateContextAsync(TicketScenario.Owner, AuthConstants.Manager);
    var page = await context.NewPageAsync();
    await page.GotoAsync("/stats/");

    await page.Locator("#logout-button").ClickAsync();

    await Expect(page).ToHaveURLAsync("/login");
    Assert.DoesNotContain(await context.CookiesAsync(), cookie => cookie.Name == ".AspNetCore.Cookies");
  }

  [Fact]
  public async Task LatestWeek_NoResponseTimes_ShowsClosureCountWithoutAMedian()
  {
    var store = new TestStorage();
    store.SeedTicket(1, new()
    {
      PartitionKey = TicketScenario.Owner, SelfAssignedAtCreation = false, IsClosed = true, LastUpdated = AppFactory.Now.UtcDateTime.Date.AddDays(-7)
    });
    await using var context = await chromium.CreateContextAsync(TicketScenario.Owner, AuthConstants.Manager);
    await context.Clock.SetFixedTimeAsync(AppFactory.Now.UtcDateTime);
    var page = await context.NewPageAsync();

    await page.GotoAsync("/stats/");

    await Expect(page.Locator("#latest-week-count")).ToHaveTextAsync("1");
    await Expect(page.Locator("#latest-week-response")).ToHaveTextAsync("No data");
  }

  [Fact]
  public async Task SortParents_LastWeekHasClosedTickets_UpdatesRankingAndDisplaysWeeklyMedian()
  {
    var store = new TestStorage();
    var today = AppFactory.Now.UtcDateTime.Date;
    var tickets = new[] { ("Zoe", 60), ("Alice", 5400), ("Zoe", 10800) };
    foreach (var (index, (parent, seconds)) in tickets.Index())
    {
      store.SeedTicket(index + 1, new TicketEntity
      {
        PartitionKey = TicketScenario.Owner, IsClosed = true, ParentName = parent,
        ParentEmail = $"{parent}@example.test", Created = today.AddDays(-8),
        LastUpdated = today.AddDays(-7), TimeToFirstResponse = seconds
      });
    }

    await using var context = await chromium.CreateContextAsync(TicketScenario.Owner, AuthConstants.Manager);
    await context.Clock.SetFixedTimeAsync(today);
    var page = await context.NewPageAsync();
    await page.GotoAsync("/stats/");

    await Expect(page.Locator("#latest-week-count")).ToHaveTextAsync("3");
    await Expect(page.Locator("#latest-week-response")).ToHaveTextAsync("1 hour and 30 mins");
    await Expect(page.Locator("#assignees-table-body")).ToHaveTextAsync("No data available.");
    var names = page.Locator("#parents-table-body td:first-child");
    await Expect(names).ToHaveTextAsync(["Zoe", "Alice"]);
    var sort = page.GetByRole(AriaRole.Button, new() { Name = "Parent name" });
    await sort.ClickAsync();
    await Expect(names).ToHaveTextAsync(["Alice", "Zoe"]);
    await sort.ClickAsync();
    await Expect(names).ToHaveTextAsync(["Zoe", "Alice"]);
  }
}
