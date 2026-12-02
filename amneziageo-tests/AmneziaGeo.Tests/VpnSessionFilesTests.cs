using AmneziaGeo.Android.Engine;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class VpnSessionFilesTests
{
    [Fact]
    public void AnAbandonedSwitchLeavesTheCommittedRequestAndPlanIntact()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new VpnSessionFiles(directory.FullName);
            var first = files.Stage(Request("first", "192.0.2.0/24"));
            Assert.True(files.TryPromote(first));

            var second = files.Stage(Request("second", "198.51.100.0/24"));
            // The service may have read the request before the UI revokes it.
            Assert.Equal("second", files.ReadStaged(second)!.Name);
            new VpnSessionFiles(directory.FullName).Drop(second);
            Assert.False(files.TryPromote(second));

            var restored = Assert.IsType<VpnRequest>(new VpnSessionFiles(directory.FullName).Read());
            Assert.Equal(first, restored.SessionId);
            Assert.Equal("first", restored.Name);
            Assert.Equal("192.0.2.0/24", Assert.Single(restored.Plan!.DirectRoutes));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PromotionReplacesTheRequestAndPlanWithTheSameStagedVersion()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new VpnSessionFiles(directory.FullName);
            Assert.True(files.TryPromote(files.Stage(Request("first", "192.0.2.0/24"))));
            var second = files.Stage(Request("second", "198.51.100.0/24"));
            Assert.Equal("first", files.Read()!.Name);

            Assert.True(files.TryPromote(second));
            files.Drop(second);

            var restored = Assert.IsType<VpnRequest>(files.Read());
            Assert.Equal(second, restored.SessionId);
            Assert.Null(files.ReadStaged(second));
            Assert.Equal("second", restored.Name);
            Assert.Equal("198.51.100.0/24", Assert.Single(restored.Plan!.DirectRoutes));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void ResumeDropsAppProxyRulesFromLegacyFullPlans(bool full, bool attributed, bool dropAppRule)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new VpnSessionFiles(directory.FullName);
            var request = Request("saved", "192.0.2.0/24");
            files.Write(request with
            {
                AppMode = "include",
                AppList = ["com.example.tunnel"],
                BypassApps = ["com.example.bypass"],
                Plan = request.Plan! with
                {
                    FullTunnel = full,
                    TunnelApps = attributed ? ["com.example.tunnel"] : [],
                    ExpandedRules = [new(new GeoRule(GeoRuleKind.App, "com.example.tunnel"), [], [])]
                }
            });

            var restored = Assert.IsType<VpnRequest>(files.Read());
            Assert.Equal(full, restored.Plan!.FullTunnel);
            Assert.Equal(dropAppRule ? null : "include", restored.AppMode);
            Assert.Equal(dropAppRule ? null : new[] { "com.example.tunnel" }, restored.AppList);
            Assert.Equal(attributed && !dropAppRule ? 1 : 0, restored.Plan.TunnelApps.Count);
            Assert.Equal(dropAppRule ? 0 : 1, restored.Plan.ExpandedRules.Count);
            Assert.Equal("com.example.bypass", Assert.Single(restored.BypassApps!));
            Assert.Equal("192.0.2.0/24", Assert.Single(restored.Plan.DirectRoutes));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static VpnRequest Request(string name, string range) =>
        new("config", name, null, null, 0, false, null, 0,
            Plan: GeoRoutingPlan.Full with { DirectRoutes = [range] });
}
