using Xunit;

namespace AmneziaGeo.Tests;

public sealed class AndroidTransportWiringTests
{
    [Fact]
    public void DirectConnectionDoesNotFallBackToLegacyWebSocket()
    {
        using var source = new StreamReader(Assert.IsAssignableFrom<Stream>(
            typeof(AndroidTransportWiringTests).Assembly.GetManifestResourceStream("AndroidAgentConnection.cs")));
        var code = source.ReadToEnd();

        Assert.DoesNotMatch(@"\bFront\s*\(", code);
        Assert.DoesNotContain("FrontRedial.Wanted", code, StringComparison.Ordinal);
    }
}
