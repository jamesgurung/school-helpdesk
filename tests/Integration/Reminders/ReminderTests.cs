using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Reminders;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Reminders")]
public class ReminderTests
{
  private static readonly DateTimeOffset scheduled = new(2026, 3, 30, 6, 30, 0, TimeSpan.Zero);
  private readonly PendingEmailQueue queue = new();

  [Theory]
  [InlineData(false, true, null, true)]
  [InlineData(false, true, 17, true)]
  [InlineData(false, true, 16, false)]
  [InlineData(false, true, 15, false)]
  [InlineData(true, true, 17, false)]
  [InlineData(false, false, 17, false)]
  public async Task RunOnce_TicketEligibility_OnlyNotifiesKnownAssigneesOfDueOpenTickets(bool closed, bool knownStaff, int? hoursWaiting, bool expected)
  {
    var storage = new TestStorage();
    using var mailbox = new TestMailbox();
    const string assignee = "lee@example.test";
    if (knownStaff) School.Instance.StaffByEmail.Add(assignee, new Staff { Email = assignee, FirstName = "Lee" });
    storage.SeedTicket(27, new TicketEntity
    {
      PartitionKey = assignee, Title = "Missing timetable", IsClosed = closed,
      WaitingSince = hoursWaiting.HasValue ? scheduled.UtcDateTime.AddHours(-hoursWaiting.Value) : null
    });

    await RunMondayMorningAsync();

    Assert.Equal(1, queue.ReceiveCount);
    if (expected)
    {
      var message = Assert.Single(mailbox.Messages);
      Assert.Equal(TestMailbox.ExpectedRecipient(assignee), message.GetProperty("To").GetString());
      Assert.Equal("Ticket Reminder", message.GetProperty("Subject").GetString());
      Assert.Contains("Ticket #27", message.GetProperty("TextBody").GetString());
    }
    else
    {
      Assert.Empty(mailbox.Messages);
    }
  }

  [Theory]
  [InlineData(-2, 0)]
  [InlineData(0, 2)]
  public async Task RunOnce_HolidayBoundary_SkipsBothRemindersAndQueue(int startOffset, int endOffset)
  {
    new TicketScenario().SeedTicket();
    using var mailbox = new TestMailbox();
    var today = DateOnly.FromDateTime(scheduled.UtcDateTime);
    School.Instance.Holidays.Add(new Holiday { Start = today.AddDays(startOffset), End = today.AddDays(endOffset) });

    await RunMondayMorningAsync();

    Assert.Empty(mailbox.Messages);
    Assert.Equal(0, queue.ReceiveCount);
  }

  [Fact]
  public async Task RunOnce_BetweenHolidays_ResumesRemindersAndQueue()
  {
    new TicketScenario().SeedTicket();
    using var mailbox = new TestMailbox();
    var today = DateOnly.FromDateTime(scheduled.UtcDateTime);
    School.Instance.Holidays =
    [
      new() { Start = today.AddDays(-7), End = today.AddDays(-1) },
      new() { Start = today.AddDays(1), End = today.AddDays(7) }
    ];

    await RunMondayMorningAsync();

    Assert.Equal(TestMailbox.ExpectedRecipient(TicketScenario.Owner), Assert.Single(mailbox.Messages).GetProperty("To").GetString());
    Assert.Equal(1, queue.ReceiveCount);
  }

  [Fact]
  public async Task RunOnce_ReminderDeliveryFails_StillChecksTheQueue()
  {
    new TicketScenario().SeedTicket();
    using var mailbox = new TestMailbox { RejectRequests = true };

    await RunMondayMorningAsync();

    Assert.Single(mailbox.Messages);
    Assert.Equal(1, queue.ReceiveCount);
  }

  [Fact]
  public async Task RunOnce_BadQueueMessage_PreservesItForRetryAfterSendingReminders()
  {
    new TicketScenario().SeedTicket();
    using var mailbox = new TestMailbox();
    queue.Enqueue("invalid", "invalid JSON");

    await RunMondayMorningAsync();

    Assert.Single(mailbox.Messages);
    Assert.Equal(1, queue.ReceiveCount);
    Assert.Equal(["invalid"], queue.PendingIds);
  }

  private static async Task RunMondayMorningAsync()
  {
    var clock = new FakeTimeProvider(scheduled.AddMinutes(-1));
    using var service = new ReminderService(clock, NullLogger<ReminderService>.Instance);
    var run = service.RunOnceAsync(TestContext.Current.CancellationToken);
    Assert.False(run.IsCompleted);
    clock.Advance(TimeSpan.FromMinutes(1));
    await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
  }
}
