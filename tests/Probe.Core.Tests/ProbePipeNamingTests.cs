using Probe.Core.Collector;
using Xunit;

namespace Probe.Core.Tests;

public sealed class ProbePipeNamingTests
{
    [Theory]
    [InlineData("my-session-runtime", "my-session")]
    [InlineData("probe-net-0123456789ab-runtime", "probe-net-0123456789ab")]
    [InlineData("  custom-PIPE-RUNTIME  ", "custom-PIPE")]
    public void TryExtractPrefixFromRuntimePipe_ValidRuntimePipe_ReturnsPrefix(string input, string expectedPrefix)
    {
        var ok = ProbePipeNaming.TryExtractPrefixFromRuntimePipe(input, out var prefix);

        Assert.True(ok);
        Assert.Equal(expectedPrefix, prefix);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-runtime")]
    [InlineData("my-session")]
    [InlineData("my-session-control")]
    public void TryExtractPrefixFromRuntimePipe_InvalidOrNonRuntimePipe_ReturnsFalse(string? input)
    {
        var ok = ProbePipeNaming.TryExtractPrefixFromRuntimePipe(input, out var prefix);

        Assert.False(ok);
        Assert.Equal(string.Empty, prefix);
    }
}
