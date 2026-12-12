namespace SchoolHelpdesk.Tests.Unit.Attachments;

[Trait("Category", "Unit")]
[Trait("Feature", "Attachments")]
public class AttachmentValidationTests
{
  [Theory]
  [InlineData("report.PDF", 1)]
  [InlineData("accounts.xlsx", 10 * 1024 * 1024)]
  [InlineData("photo.jpeg", 1024)]
  public void ValidateAttachment_AllowedFile_AcceptsUpload(string name, long length)
  {
    Assert.True(Attachment.ValidateAttachment(name, length, out var error));
    Assert.Null(error);
  }

  [Theory]
  [InlineData("empty.txt", 0, "Attachment cannot be empty.")]
  [InlineData("large.pdf", 10 * 1024 * 1024 + 1, "Attachment size exceeds the limit of 10 MB.")]
  [InlineData("report.exe", 1, "Invalid file type.")]
  [InlineData("readme", 1, "Invalid file type.")]
  [InlineData("a..b.txt", 1, "Attachment file name cannot contain relative paths.")]
  public void ValidateAttachment_InvalidFile_ReportsReason(string name, long length, string expectedError)
  {
    Assert.False(Attachment.ValidateAttachment(name, length, out var error));
    Assert.Equal(expectedError, error);
  }

  [Theory]
  [InlineData(100, true)]
  [InlineData(101, false)]
  public void ValidateAttachment_NameLength_EnforcesHundredCharacterLimit(int length, bool allowed)
  {
    var name = new string('a', length - 4) + ".txt";
    Assert.Equal(allowed, Attachment.ValidateAttachment(name, 1, out _));
  }

  [Fact]
  public void ValidateAttachment_NegativeContentLength_RejectsUpload() => Assert.False(Attachment.ValidateAttachment("report.pdf", -1, out _));
}
