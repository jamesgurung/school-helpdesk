using System.Globalization;

namespace SchoolHelpdesk.Tests.Unit.ResponseTimes;

[Collection("School state")]
[Trait("Category", "Unit")]
[Trait("Feature", "ResponseTimes")]
public class ResponseTimeCalculatorTests
{
  [Theory]
  [InlineData("2025-03-03 08:00", "2025-03-03 08:30", 0)]
  [InlineData("2025-03-03 08:00", "2025-03-03 09:00", 1800)]
  [InlineData("2025-03-03 08:30", "2025-03-03 16:30", 28800)]
  [InlineData("2025-03-03 16:30", "2025-03-03 17:00", 0)]
  [InlineData("2025-03-07 16:00", "2025-03-10 09:00", 3600)]
  [InlineData("2025-03-08 09:00", "2025-03-09 15:00", 0)]
  [InlineData("2025-03-10 16:00", "2025-03-13 09:00", 3600)]
  [InlineData("2025-03-03 11:00", "2025-03-03 10:00", 0)]
  public void Calculate_ParentWait_ReturnsSecondsWithinSchoolHours(string start, string end, int expected)
  {
    School.Instance = new School { Holidays = [new Holiday { Start = new(2025, 3, 11), End = new(2025, 3, 12) }] };
    Message[] conversation = [
      new() { Timestamp = DateTime.ParseExact(start, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) },
      new() { Timestamp = DateTime.ParseExact(end, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), IsEmployee = true }
    ];

    var (First, Average) = ResponseTimeCalculator.Calculate(conversation, null);

    Assert.Equal(expected, First);
    Assert.Null(Average);
  }

  [Theory]
  [InlineData(true, "Private note", null)]
  [InlineData(true, "#CLOSE", 900)]
  [InlineData(false, "Here is the answer", 900)]
  public void Calculate_FirstStaffMessage_CountsPublicReplyOrClose(bool isPrivate, string content, int? expected)
  {
    School.Instance = new School { Holidays = [] };
    var opened = new DateTime(2025, 3, 3, 10, 0, 0);
    Message[] conversation = [
      new() { Timestamp = opened },
      new() { Timestamp = opened.AddMinutes(15), IsEmployee = true, IsPrivate = isPrivate, Content = content }
    ];

    Assert.Equal(expected, ResponseTimeCalculator.Calculate(conversation, "Staff").First);
  }

  [Fact]
  public void Calculate_AssignmentChanges_MeasuresOnlyWaitsAnsweredByCurrentAssignee()
  {
    School.Instance = new School { Holidays = [] };
    var opened = new DateTime(2025, 3, 3, 10, 0, 0);
    Message[] conversation = [
      new() { Timestamp = opened },
      new() { Timestamp = opened.AddMinutes(2), IsEmployee = true, IsPrivate = true, Content = "#assign ALEX" },
      new() { Timestamp = opened.AddMinutes(5), IsEmployee = true, AuthorName = "Other Staff" },
      new() { Timestamp = opened.AddMinutes(8), IsEmployee = true, AuthorName = "Alex" },
      new() { Timestamp = opened.AddMinutes(12) },
      new() { Timestamp = opened.AddMinutes(14) },
      new() { Timestamp = opened.AddMinutes(16), IsEmployee = true, AuthorName = "Alex" },
      new() { Timestamp = opened.AddMinutes(17), IsEmployee = true, IsPrivate = true, Content = "#assign Other Staff" },
      new() { Timestamp = opened.AddMinutes(20) },
      new() { Timestamp = opened.AddMinutes(35), IsEmployee = true, AuthorName = "Alex" }
    ];

    var (First, Average) = ResponseTimeCalculator.Calculate(conversation, "Alex");

    Assert.Equal(300, First);
    Assert.Equal(300, Average);
  }

  [Fact]
  public void Calculate_CreatorTakesTicketLater_CountsTheReply()
  {
    School.Instance = new School { Holidays = [] };
    var opened = new DateTime(2025, 3, 3, 10, 0, 0);
    Message[] conversation = [
      new() { Timestamp = opened, IsEmployee = true, AuthorName = "Alex" },
      new() { Timestamp = opened.AddMinutes(5), IsEmployee = true, IsPrivate = true, Content = "#assign Alex" },
      new() { Timestamp = opened.AddMinutes(10), IsEmployee = true, AuthorName = "Alex", Content = "Done" }
    ];

    var (first, average) = ResponseTimeCalculator.Calculate(conversation, "Alex");

    Assert.Equal(600, first);
    Assert.Equal(300, average);
  }

  [Theory]
  [InlineData(-1, false)]
  [InlineData(0, true)]
  [InlineData(1, true)]
  [InlineData(10 * TimeSpan.TicksPerMillisecond, true)]
  [InlineData(10 * TimeSpan.TicksPerMillisecond + 1, false)]
  public void CalculateForTicket_LegacyAssignmentBeforeReassignment_OnlyAllowsSmallCreationDelay(long delayTicks, bool expectedSelfAssigned)
  {
    School.Instance = new School { Holidays = [] };
    var opened = new DateTime(2025, 3, 3, 10, 0, 0);
    var ticket = new TicketEntity { AssigneeName = "Sam" };
    Message[] conversation = [
      new() { Timestamp = opened, IsEmployee = true, AuthorName = "Alex" },
      new() { Timestamp = opened.AddTicks(delayTicks), IsEmployee = true, IsPrivate = true, AuthorName = "Alex", Content = "#assign Alex" },
      new() { Timestamp = opened.AddMinutes(1), IsEmployee = true, IsPrivate = true, AuthorName = "Alex", Content = "#assign Sam" },
      new() { Timestamp = opened.AddMinutes(5), IsEmployee = true, AuthorName = "Sam", Content = "Done" }
    ];

    var (first, average) = ResponseTimeCalculator.CalculateForTicket(ticket, conversation);

    Assert.Equal(expectedSelfAssigned, ticket.SelfAssignedAtCreation);
    Assert.Equal(expectedSelfAssigned ? null : 300, first);
    Assert.Equal(expectedSelfAssigned ? null : 240, average);
  }

  [Fact]
  public void Calculate_AssigneeOpenedTicket_OmitsBothDurations()
  {
    Message[] conversation = [new() { AuthorName = "ALEX", IsEmployee = true }, new() { IsEmployee = true }];

    var (First, Average) = ResponseTimeCalculator.Calculate(conversation, "Alex");

    Assert.Null(First);
    Assert.Null(Average);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  public void Calculate_NoFollowUp_OmitsBothDurations(int count)
  {
    var conversation = Enumerable.Range(0, count).Select(_ => new Message()).ToList();
    var (First, Average) = ResponseTimeCalculator.Calculate(conversation, null);

    Assert.Null(First);
    Assert.Null(Average);
  }

  [Fact]
  public void Calculate_MissingConversation_ReportsParameter() => Assert.Throws<ArgumentNullException>("messages", () => ResponseTimeCalculator.Calculate(null, "Alex"));
}
