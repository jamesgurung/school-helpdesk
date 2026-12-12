using System.Globalization;
using System.Runtime.InteropServices;

namespace SchoolHelpdesk;

public class ReminderService(TimeProvider timeProvider, ILogger<ReminderService> logger) : BackgroundService
{
  private static readonly TimeZoneInfo ukTimeZone = TimeZoneInfo.FindSystemTimeZoneById(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "GMT Standard Time" : "Europe/London");

  public ReminderService(ILogger<ReminderService> logger) : this(TimeProvider.System, logger) { }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      await RunOnceAsync(stoppingToken);
    }
  }

  internal static DateTime CalculateNextRun(DateTime utcNow)
  {
    var ukNow = TimeZoneInfo.ConvertTimeFromUtc(utcNow, ukTimeZone);
    var ukNext = new DateTime(ukNow.Year, ukNow.Month, ukNow.Day, 7, 30, 0);
    if (ukNow >= ukNext) ukNext = ukNext.AddDays(1);
    if (ukNext.DayOfWeek == DayOfWeek.Saturday) ukNext = ukNext.AddDays(2);
    else if (ukNext.DayOfWeek == DayOfWeek.Sunday) ukNext = ukNext.AddDays(1);
    return TimeZoneInfo.ConvertTimeToUtc(ukNext, ukTimeZone);
  }

  internal async Task RunOnceAsync(CancellationToken stoppingToken)
  {
    var utcNow = timeProvider.GetUtcNow().UtcDateTime;
    var delay = CalculateNextRun(utcNow) - utcNow;
    await Task.Delay(delay, timeProvider, stoppingToken);

    var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
    if (School.Instance.Holidays.Any(h => h.Start <= today && h.End >= today))
    {
      logger.LogInformation("Today is a holiday, skipping reminders");
      return;
    }

    try
    {
      await SendRemindersAsync();
      logger.LogInformation("Sent reminder emails");
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Error sending reminder emails");
    }
    try
    {
      await QueueService.ProcessPendingEmailsAsync();
      logger.LogInformation("Processed pending emails from queue");
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Error processing pending emails from queue");
    }
  }

  private async Task SendRemindersAsync()
  {
    var allTickets = await TableService.GetAllTicketsAsync();
    var now = timeProvider.GetUtcNow().UtcDateTime;
    var openTickets = allTickets.Where(t => !t.IsClosed && (t.WaitingSince is null || now - t.WaitingSince > TimeSpan.FromHours(16)));

    foreach (var ticket in openTickets)
    {
      var id = int.Parse(ticket.RowKey, CultureInfo.InvariantCulture);
      if (!School.Instance.StaffByEmail.TryGetValue(ticket.PartitionKey, out var staff)) continue;
      await EmailService.SendTicketUpdateEmailAsync(id, ticket, staff, TicketUpdateAction.Reminder);
    }
  }
}
