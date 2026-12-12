using Microsoft.Extensions.Time.Testing;
using SchoolHelpdesk.Pages;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Statistics;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Statistics")]
[Trait("Infrastructure", "InProcess")]
public class StatsModelTests
{
  private readonly FakeTimeProvider clock = new(AppFactory.Now);

  [Fact]
  public async Task OnGet_EmptyTable_ReturnsEmptyReport()
  {
    _ = new TestStorage();
    School.Instance.Holidays = null;
    var model = new StatsModel(clock);

    await model.OnGetAsync();

    Assert.Empty(model.Weeks);
    Assert.Empty(model.Parents);
    Assert.Empty(model.Assignees);
  }

  [Theory]
  [InlineData(3, false)]
  [InlineData(4, true)]
  public async Task OnGet_ClosedTicketsInSchoolWeek_ReturnsMedianAndHolidayFlag(int holidayEnd, bool fullHoliday)
  {
    var store = new TestStorage();
    var week = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7);
    while (week.DayOfWeek != DayOfWeek.Monday) week = week.AddDays(-1);
    var monday = DateOnly.FromDateTime(week);
    School.Instance.Holidays =
    [
      new() { Start = monday.AddDays(7), End = monday.AddDays(11) },
      new() { Start = monday, End = monday.AddDays(holidayEnd) }
    ];
    store.SeedTicket(1, new() { PartitionKey = "staff", LastUpdated = week, IsClosed = true, TimeToFirstResponse = 60 });
    store.SeedTicket(2, new() { PartitionKey = "staff", LastUpdated = week.AddDays(6), IsClosed = true, TimeToFirstResponse = 180 });
    store.SeedTicket(3, new() { PartitionKey = "staff", LastUpdated = week, IsClosed = false, TimeToFirstResponse = 900 });
    store.SeedTicket(4, new() { PartitionKey = "staff", LastUpdated = week.AddYears(-1), IsClosed = true, TimeToFirstResponse = 1 });

    var model = new StatsModel(clock);
    await model.OnGetAsync();

    Assert.Equal(new WeeklyStats(monday, false, fullHoliday, 2, 120), Assert.Single(model.Weeks));
  }

  [Fact]
  public async Task OnGet_RecentActivity_GroupsFamiliesAndRanksStaffWithAtLeastThreeTickets()
  {
    var store = new TestStorage();
    var lastWeek = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7);
    for (var id = 1; id <= 6; id++)
    {
      store.SeedTicket(id, new() {
        PartitionKey = id <= 3 ? "alex" : "sam",
        AssigneeName = id <= 3 ? "Alex" : "Sam",
        ParentEmail = id <= 3 ? "family@example.test" : "another@example.test",
        ParentName = id <= 2 ? "Ms Jones" : id == 3 ? "Mrs Jones" : "Mr Brown",
        StudentFirstName = id <= 2 ? "Jo" : id == 3 ? "Sam" : "Pat",
        StudentLastName = id <= 3 ? "Jones" : "Brown",
        LastUpdated = id == 6 ? lastWeek.AddDays(-140) : lastWeek,
        TimeToFirstResponse = 60,
        AverageAssigneeResponseTime = id == 3 ? null : id * 60
      });
    }

    var model = new StatsModel(clock);

    await model.OnGetAsync();

    Assert.Equal([
      new ParentStats("Ms Jones, Mrs Jones", "Jo Jones, Sam Jones", 3),
      new ParentStats("Mr Brown", "Pat Brown", 2)
    ], model.Parents);
    Assert.Equal(new AssigneeStats("Alex", 3, 90), Assert.Single(model.Assignees));
  }

  [Fact]
  public async Task OnGet_AssigneeWithoutMeasuredResponses_ReportsUnknownAverageInsteadOfZero()
  {
    var store = new TestStorage();
    var lastWeek = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7);
    for (var id = 1; id <= 3; id++)
    {
      store.SeedTicket(id, new()
      {
        PartitionKey = "lee", AssigneeName = "Lee", LastUpdated = lastWeek, TimeToFirstResponse = 30
      }, hydrateCache: false);
    }

    var model = new StatsModel(clock);
    await model.OnGetAsync();

    Assert.Equal(new AssigneeStats("Lee", 3, null), Assert.Single(model.Assignees));
  }

  [Fact]
  public async Task OnGet_MoreThanTenFamilies_ReturnsTenHighestCountsInOrder()
  {
    var store = new TestStorage();
    var lastWeek = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7);
    var id = 0;
    for (var count = 1; count <= 11; count++)
    {
      for (var i = 0; i < count; i++)
      {
        store.SeedTicket(++id, new() {
          PartitionKey = "staff", ParentEmail = $"parent{count}@example.test",
          LastUpdated = lastWeek, TimeToFirstResponse = 60
        }, hydrateCache: false);
      }
    }

    var model = new StatsModel(clock);

    await model.OnGetAsync();

    Assert.Equal(Enumerable.Range(2, 10).Reverse(), model.Parents.Select(parent => parent.Count));
  }

  [Fact]
  public async Task OnGet_ClosedTicketWithoutResponse_CountsClosure()
  {
    var store = new TestStorage();
    store.SeedTicket(1, new()
    {
      PartitionKey = "staff", SelfAssignedAtCreation = false, IsClosed = true, LastUpdated = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7)
    });
    var model = new StatsModel(clock);

    await model.OnGetAsync();

    Assert.Equal(1, model.Weeks.Sum(week => week.TicketsClosed));
    Assert.Null(Assert.Single(model.Weeks).AverageTimeToFirstResponse);
  }

  [Fact]
  public async Task OnGet_MixedClosures_CountsAllButOnlyMeasuresRecordedResponses()
  {
    var store = new TestStorage();
    var day = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7);
    store.SeedTicket(1, new() { PartitionKey = "staff", SelfAssignedAtCreation = false, IsClosed = true, LastUpdated = day });
    store.SeedTicket(2, new() { PartitionKey = "staff", IsClosed = true, LastUpdated = day, TimeToFirstResponse = 120 });
    var model = new StatsModel(clock);

    await model.OnGetAsync();

    var week = Assert.Single(model.Weeks);
    Assert.Equal(2, week.TicketsClosed);
    Assert.Equal(120, week.AverageTimeToFirstResponse);
  }

  [Theory]
  [InlineData(null, null, 0)]
  [InlineData(null, 120, 3)]
  [InlineData(true, 120, 0)]
  [InlineData(false, 120, 3)]
  public async Task OnGet_StoredAssignmentAndResponseTime_UsesOnlyTableData(bool? selfAssigned, int? firstResponse, int expectedCount)
  {
    var store = new TestStorage();
    var day = clock.GetUtcNow().UtcDateTime.Date.AddDays(-7);
    for (var id = 1; id <= 3; id++)
    {
      store.SeedTicket(id, new()
      {
        PartitionKey = "lee", AssigneeName = "Lee", ParentEmail = "family@example.test",
        IsClosed = true, Created = day, LastUpdated = day.AddHours(1), SelfAssignedAtCreation = selfAssigned,
        TimeToFirstResponse = firstResponse, AverageAssigneeResponseTime = 60
      });
      store.SetBlob("messages", $"{id.ToRowKey()}.json", "Invalid JSON should never be read");
    }

    var model = new StatsModel(clock);
    await model.OnGetAsync();

    Assert.Equal(expectedCount, model.Weeks.Sum(week => week.TicketsClosed));
    Assert.Equal(expectedCount, model.Parents.Sum(parent => parent.Count));
    Assert.Equal(expectedCount, model.Assignees.Sum(staff => staff.Count));
  }
}
