namespace SchoolHelpdesk.Tests.Unit.Mail;

[Collection("School state")]
[Trait("Category", "Unit")]
[Trait("Feature", "Mail")]
public class TextFormattingTests
{
  [Theory]
  [InlineData(null, "")]
  [InlineData(" \t ", "")]
  [InlineData(" A & B\r\n<room> ", "A &amp; B\n&lt;room&gt;")]
  public void CleanText_PlainText_EncodesMarkupAndNormalisesLineEndings(string input, string expected) => Assert.Equal(expected, TextFormatting.CleanText(input));

  [Theory]
  [InlineData("Thanks!", "New question", true, "Thanks!")]
  [InlineData("Thanks!", "New question", false, "New question")]
  [InlineData(null, " ##New question ", false, "New question")]
  public void ParseEmailBody_MultipartMessage_SelectsRequestedText(string stripped, string text, bool reply, string expected)
  {
    var body = TextFormatting.ParseEmailBody(text, "<p>Hello</p><img src='photo.jpg'>", stripped, reply);

    Assert.Equal(expected, body.MessageText);
    Assert.Contains("Hello", body.SanitizedHtml);
    Assert.DoesNotContain("<img", body.SanitizedHtml, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void ParseEmailBody_HtmlOnlyMessage_ConvertsBodyText()
  {
    var body = TextFormatting.ParseEmailBody(null, "<p>School &amp; home</p>", null, false);

    Assert.Equal("School & home", body.MessageText);
  }

  [Fact]
  public void RemoveEmptyLines_MultipleBlankLines_PreservesSingleParagraphBreak()
  {
    var text = TextFormatting.RemoveEmptyLines("\r\nFirst  \r\n  \r\n\r\n\r\nSecond\r\n");

    Assert.Equal("First\n\nSecond", text.ReplaceLineEndings("\n"));
  }

  [Theory]
  [InlineData("On Tuesday, School wrote:")]
  [InlineData("-----Original Message-----")]
  [InlineData("**From:** School")]
  [InlineData("Sent from my phone")]
  [InlineData("School Office <office@example.test>")]
  [InlineData(">")]
  [InlineData(">>")]
  [InlineData("> School Office <office@example.test>")]
  public void ExtractReply_ConversationDelimiter_RemovesPreviousMessage(string delimiter)
  {
    School.Instance = new() { SchoolName = "School Office", HelpdeskEmail = "office@example.test" };

    Assert.Equal("New reply", TextFormatting.ExtractReply($"New reply\r\n{delimiter}\r\nOld message"));
  }

  [Theory]
  [InlineData("New reply\r\n\r\n  > Previous message\r\n>\r\n>> Older reply\r\n", "New reply\n\n  > Previous message")]
  [InlineData("Thanks.\n>\n> Here are the times.\n> 10:30 on Monday\n> 11:30 on Tuesday", "Thanks.")]
  [InlineData("> Quoted text\n>\n> More text", "> Quoted text")]
  [InlineData("New reply\n> Old reply\nOn Tuesday, School wrote:\nOlder email", "New reply\n> Old reply")]
  public void ExtractReply_QuoteBeforeDelimiter_PreservesTextUpToFirstDelimiter(string message, string expected)
  {
    School.Instance = new() { SchoolName = "School Office", HelpdeskEmail = "office@example.test" };

    Assert.Equal(expected, TextFormatting.ExtractReply(message));
  }

  [Theory]
  [InlineData("The charge needs approval if:\n> £20")]
  [InlineData("Outside temperature\n> -5°C")]
  [InlineData("Expected attendance\n> 30 pupils")]
  [InlineData("Target\n>=90%")]
  [InlineData("New reply\n> Previous message")]
  [InlineData("> Question\nAnswer\n> Another question\nSecond answer\n> Signature")]
  [InlineData("> Options\n> 10:30 on Monday\nMonday works.\n> Other times\n> 11:30 on Tuesday")]
  public void ParseEmailBody_NoStrippedReplyOrDelimiter_PreservesAmbiguousQuotesAndComparisons(string message)
  {
    School.Instance = new() { SchoolName = "School Office", HelpdeskEmail = "office@example.test" };

    var body = TextFormatting.ParseEmailBody(message, null, null, true);

    Assert.Equal(message, body.MessageText.ReplaceLineEndings("\n"));
  }
}
