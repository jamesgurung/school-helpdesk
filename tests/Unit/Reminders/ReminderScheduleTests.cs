using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace SchoolHelpdesk.Tests.Unit.Reminders;

[Trait("Category", "Unit")]
[Trait("Feature", "Reminders")]
public class ReminderScheduleTests
{
  public static TheoryData<DateTime, DateTime> Schedule => new()
  {
    { new(2026, 3, 27, 7, 29, 59, DateTimeKind.Utc), new(2026, 3, 27, 7, 30, 0, DateTimeKind.Utc) },
    { new(2026, 3, 27, 7, 30, 0, DateTimeKind.Utc), new(2026, 3, 30, 6, 30, 0, DateTimeKind.Utc) },
    { new(2026, 3, 29, 5, 0, 0, DateTimeKind.Utc), new(2026, 3, 30, 6, 30, 0, DateTimeKind.Utc) },
    { new(2026, 10, 24, 6, 0, 0, DateTimeKind.Utc), new(2026, 10, 26, 7, 30, 0, DateTimeKind.Utc) }
  };

  [Theory]
  [MemberData(nameof(Schedule))]
  public void CalculateNextRun_AroundClockChanges_ChoosesNextWeekdayAt0730InLondon(DateTime utcNow, DateTime expected)
  {
    var next = ReminderService.CalculateNextRun(utcNow);

    Assert.Equal(DateTimeKind.Utc, next.Kind);
    Assert.Equal(expected, next);
  }

  [Fact]
  public async Task RunOnce_CancelledWhileWaiting_StopsBeforeDelivery()
  {
    using var service = new ReminderService(new FakeTimeProvider(), NullLogger<ReminderService>.Instance);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

    var run = service.RunOnceAsync(stop.Token);
    await stop.CancelAsync();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
  }
}
