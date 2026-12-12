using Microsoft.Playwright;
using SchoolHelpdesk.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace SchoolHelpdesk.Tests.Integration.Tickets;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Infrastructure", "Browser")]
[Trait("Feature", "Tickets")]
public sealed class TicketBrowserTests(BrowserFixture chromium) : IAsyncLifetime
{
  private IBrowserContext context;
  private IPage page;

  public async ValueTask InitializeAsync()
  {
    var school = new TicketScenario();
    school.SeedTicket();
    await BlobService.CreateConversationAsync(1, new Message
    {
      AuthorName = TicketScenario.ParentName, Timestamp = TicketScenario.Opened, Content = "Which book do we need?"
    });
    school.Storage.SeedTicket(2, new TicketEntity
    {
      PartitionKey = TicketScenario.Owner, Title = "Archive report", IsClosed = true,
      Created = DateTime.UnixEpoch, LastUpdated = DateTime.UnixEpoch
    });

    context = await chromium.CreateContextAsync(TicketScenario.Owner);
    await context.Clock.InstallAsync(new() { TimeDate = AppFactory.Now.UtcDateTime });
    page = await context.NewPageAsync();
    await page.GotoAsync("/tickets/");
    await Expect(page.Locator(".ticket-title")).ToHaveTextAsync("Homework");
  }

  [Fact]
  public async Task ChangeStatus_AuthenticatedBrowser_RequiresIssuedTokenAndEndsAccessOnLogout()
  {
    // A session older than a day must be renewed from the synthetic staff directory.
    await chromium.SetSessionAsync(context, TicketScenario.Owner, TimeSpan.FromDays(2));
    var original = Assert.Single(await context.CookiesAsync(), cookie => cookie.Name == ".AspNetCore.Cookies");
    await page.ReloadAsync();
    var cookies = await context.CookiesAsync();
    var login = Assert.Single(cookies, cookie => cookie.Name == original.Name);
    Assert.NotEqual(original.Value, login.Value);
    Assert.True(login.Secure && login.HttpOnly);
    Assert.Equal(SameSiteAttribute.Lax, login.SameSite);
    Assert.Contains(cookies, cookie => cookie.Name.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));
    Assert.Equal(TicketScenario.Owner, await page.EvaluateAsync<string>("currentUserEmail"));
    await Expect(page.Locator("script[src^='/js/site.js']")).ToHaveCountAsync(1);

    Assert.Equal(400, await page.EvaluateAsync<int>("""
      async () => (await fetch('/api/tickets/1/status', {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ assigneeEmail: currentUserEmail, isClosed: true })
      })).status
      """));
    Assert.False((await TableService.GetTicketAsync(1)).IsClosed);

    // Exercise the actual bundled request helper and the antiforgery cookie held by Chromium.
    Assert.Equal(200, await page.EvaluateAsync<int>("""
      async () => (await apiRequest('PUT', '/api/tickets/1/status',
        { assigneeEmail: currentUserEmail, isClosed: true }, 'Close ticket')).status
      """));
    Assert.True((await TableService.GetTicketAsync(1)).IsClosed);

    await page.Locator("#logout-button").ClickAsync();
    await Expect(page).ToHaveURLAsync("/login");
    Assert.DoesNotContain(await context.CookiesAsync(), cookie => cookie.Name == login.Name);
    await page.GotoAsync("/tickets/");
    Assert.Equal("/login", new Uri(page.Url).AbsolutePath);
  }

  [Fact]
  public async Task Search_ChangingTitleSubstringWithEnter_ReplacesResultsWithMatchingTicket()
  {
    await page.GetByText("Search", new() { Exact = true }).ClickAsync();
    var search = page.GetByPlaceholder("Search tickets");
    var titles = page.Locator("#tickets-container .ticket-title");

    await search.FillAsync("REP");
    await search.PressAsync("Enter");
    await Expect(titles).ToHaveTextAsync(["Archive report"]);

    await search.FillAsync("work");
    await search.PressAsync("Enter");
    await Expect(titles).ToHaveTextAsync(["Homework"]);
  }

  [Fact]
  public async Task Search_UnknownTitle_ShowsEmptyResults()
  {
    await page.Clock.PauseAtAsync(TicketScenario.Opened.AddHours(2));
    await page.GetByText("Search", new() { Exact = true }).ClickAsync();
    var search = page.GetByPlaceholder("Search tickets");
    await search.FillAsync("swimming");
    await Expect(page.GetByText("No matches", new() { Exact = true })).ToBeVisibleAsync();
    await search.PressAsync("Enter");
    // Let the delayed focus handler run after the selection.
    await page.Clock.FastForwardAsync(100);

    await Expect(page.Locator("#ticket-search-autocomplete-results")).ToBeHiddenAsync();
    await Expect(page.Locator("#tickets-container")).ToHaveTextAsync("No matching tickets");
  }

  [Fact]
  public async Task SwitchTab_WithUnsentReply_RespectsDiscardDecision()
  {
    await page.GetByText("Homework", new() { Exact = true }).ClickAsync();
    await Expect(page.GetByText("Which book do we need?", new() { Exact = true })).ToBeVisibleAsync();
    var draft = page.Locator("#new-message");
    await draft.FillAsync("Please bring your textbook.");
    var discard = false;
    string prompt = null;
    page.Dialog += async (_, dialog) =>
    {
      prompt = dialog.Message;
      if (discard)
        await dialog.AcceptAsync();
      else
        await dialog.DismissAsync();
    };

    var closed = page.GetByText("Closed", new() { Exact = true });
    var active = page.Locator(".tab.active");
    await closed.ClickAsync();
    Assert.Contains("unsent text", prompt);
    await Expect(active).ToHaveAttributeAsync("data-tab", "open");
    await Expect(draft).ToHaveValueAsync("Please bring your textbook.");

    prompt = null;
    discard = true;
    await closed.ClickAsync();
    Assert.Contains("unsent text", prompt);
    await Expect(active).ToHaveAttributeAsync("data-tab", "closed");
    await Expect(draft).ToHaveValueAsync("");
  }

  [Fact]
  public async Task InsertSuggestion_GeneratedPreview_BecomesAnEditableUnsentDraft()
  {
    const string response = "Please bring your blue textbook.";
    using var model = new TestResponsesClient(response);
    await page.GetByText("Homework", new() { Exact = true }).ClickAsync();
    await Expect(page.GetByText("Which book do we need?", new() { Exact = true })).ToBeVisibleAsync();
    await page.GetByRole(AriaRole.Button, new() { Name = "Draft AI response" }).ClickAsync();
    await page.GetByLabel("How would you like to respond?").FillAsync("Bring the blue book");
    await page.GetByRole(AriaRole.Button, new() { Name = "Generate Preview" }).ClickAsync();
    await Expect(page.Locator("#generated-response")).ToHaveTextAsync(response);
    var draft = page.Locator("#new-message");
    await Expect(draft).ToHaveValueAsync("");

    await page.GetByRole(AriaRole.Button, new() { Name = "Insert and Edit" }).ClickAsync();

    await Expect(draft).ToHaveValueAsync(response);
    await Expect(draft).ToBeFocusedAsync();
    await Expect(page.Locator("#suggest-modal")).ToBeHiddenAsync();
    Assert.Single(await BlobService.GetMessagesAsync(1));
  }

  [Fact]
  public async Task OpenTicket_OnMobile_CanReturnFromConversationToList()
  {
    await page.SetViewportSizeAsync(390, 844);
    var details = page.Locator("#ticket-details");
    await Expect(details).ToBeHiddenAsync();
    await page.GetByText("Homework", new() { Exact = true }).ClickAsync();
    await Expect(page.GetByText("Which book do we need?", new() { Exact = true })).ToBeVisibleAsync();
    await page.Locator("#back-button").ClickAsync();

    await Expect(details).ToBeHiddenAsync();
    await Expect(page.Locator(".ticket-title")).ToBeInViewportAsync();
    await Expect(page).ToHaveURLAsync("/tickets/");
  }

  public async ValueTask DisposeAsync()
  {
    if (context != null)
      await context.DisposeAsync();
    chromium.VerifyBrowserRequests();
  }
}
