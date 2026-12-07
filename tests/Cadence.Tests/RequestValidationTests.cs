using Cadence.Application.Contracts;
using Xunit;

namespace Cadence.Tests;

public sealed class RequestValidationTests
{
    [Theory]
    [InlineData("Plan release", true)]
    [InlineData("   ", false)]
    [InlineData("", false)]
    public void Task_title_must_contain_non_whitespace(string title, bool expectedValid)
    {
        var isValid = new NotBlankAttribute().IsValid(title);

        Assert.Equal(expectedValid, isValid);
    }
}
