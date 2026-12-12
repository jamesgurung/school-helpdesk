namespace SchoolHelpdesk.Tests.Unit.Statistics;

[Trait("Category", "Unit")]
[Trait("Feature", "Statistics")]
public class MedianTests
{
  [Theory]
  [InlineData(1)]
  [InlineData(2)]
  [InlineData(63)]
  [InlineData(64)]
  [InlineData(65)]
  [InlineData(66)]
  [InlineData(513)]
  public void Median_UnorderedSequence_ReturnsMiddleOfProjectedValues(int count)
  {
    var values = Enumerable.Range(0, count).OrderByDescending(i => i % 5).Select(i => new { Value = i });

    Assert.Equal((count - 1) / 2m, values.Median(item => (decimal)item.Value));
  }

  [Fact]
  public void Median_FilteredStream_ReturnsMiddleAcrossAllMatchingValues()
  {
    var values = Enumerable.Range(1, 1200).Where(i => i % 3 == 0);

    Assert.Equal(601.5m, values.Median(i => (decimal)i));
  }

  [Fact]
  public void Median_DuplicateValues_CountsEachOccurrence()
  {
    int[] values = [9, 1, 1, 1, 8];

    Assert.Equal(1, values.Median(value => value));
  }

  [Fact]
  public void Median_MaximumIntegerPair_ReturnsMaximumInteger()
  {
    int[] values = [int.MaxValue, int.MaxValue];

    Assert.Equal(int.MaxValue, values.Median(value => value));
  }

  [Theory]
  [InlineData(int.MaxValue - 1, int.MaxValue, int.MaxValue - 1)]
  [InlineData(int.MinValue, int.MinValue + 1, int.MinValue + 1)]
  [InlineData(int.MinValue, int.MaxValue, 0)]
  public void Median_ExtremeIntegers_TruncatesTowardsZeroWithoutOverflow(int lower, int upper, int expected)
  {
    var values = Enumerable.Repeat(lower, 33).Concat(Enumerable.Repeat(upper, 33));

    Assert.Equal(expected, values.Median(value => value));
  }

  [Fact]
  public void Median_EmptySequence_ThrowsInvalidOperation() => Assert.Throws<InvalidOperationException>(() => Array.Empty<int>().Median(value => value));

  [Theory]
  [InlineData(true, "source")]
  [InlineData(false, "selector")]
  public void Median_MissingArgument_ReportsParameter(bool missingSource, string parameter)
  {
    var source = missingSource ? null : Array.Empty<int>();
    Func<int, int> selector = missingSource ? value => value : null;

    Assert.Throws<ArgumentNullException>(parameter, () => source.Median(selector));
  }
}
