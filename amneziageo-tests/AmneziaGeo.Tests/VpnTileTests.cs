using Xunit;

namespace AmneziaGeo.Tests;

public sealed class VpnTileTests
{
    [Fact]
    public void TileSwitchesVpnWithoutLaunchingAnActivity()
    {
        using var source = new StreamReader(Assert.IsAssignableFrom<Stream>(
            typeof(VpnTileTests).Assembly.GetManifestResourceStream("VpnTileService.cs")));
        var code = source.ReadToEnd();

        Assert.DoesNotContain("StartActivity", code, StringComparison.Ordinal);
        Assert.Contains("SetConnectionAsync(desired, allowPermissionPrompt: false)", code, StringComparison.Ordinal);
    }
}
