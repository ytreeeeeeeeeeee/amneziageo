using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Machine-vs-user routing of the composite store and the machine-store split migration.
/// </summary>
public sealed class MultiUserStoreTests : IAsyncLifetime
{
    private readonly string _machinePath = Path.Combine(Path.GetTempPath(), $"ageo-machine-{Guid.NewGuid():N}.db");
    private readonly string _userPath = Path.Combine(Path.GetTempPath(), $"ageo-user-{Guid.NewGuid():N}.db");
    private SqliteStateStore _machine = null!;
    private SqliteStateStore _user = null!;
    private ScopedStateStore _scoped = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _machine = new SqliteStateStore(_machinePath);
        _user = new SqliteStateStore(_userPath);
        await _machine.InitializeAsync();
        await _user.InitializeAsync();
        _scoped = new ScopedStateStore(_machine, _user);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _machine.ClearPool();
        _user.ClearPool();
        foreach (var path in new[] { _machinePath, _userPath })
        {
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GeoSources_RouteToMachineStore()
    {
        await _scoped.SaveGeoSourceAsync(new GeoSource("geoip-1", "geoip", "https://example/geoip", 0));

        Assert.Single(await _machine.ListGeoSourcesAsync());
        Assert.Empty(await _user.ListGeoSourcesAsync());
    }

    [Fact]
    public async Task MachineSettingKey_RoutesToMachine_UserKeyToUser()
    {
        await _scoped.SetSettingAsync("log-level", "debug");
        await _scoped.SetSettingAsync("selected-target", "home");

        Assert.Equal("debug", await _machine.GetSettingAsync("log-level"));
        Assert.Null(await _user.GetSettingAsync("log-level"));
        Assert.Equal("home", await _user.GetSettingAsync("selected-target"));
        Assert.Null(await _machine.GetSettingAsync("selected-target"));

        Assert.Equal("debug", await _scoped.GetSettingAsync("log-level"));
        Assert.Equal("home", await _scoped.GetSettingAsync("selected-target"));
    }

    [Fact]
    public async Task TheOriginOfARoutingList_LivesWithTheUser()
    {
        var list = await _scoped.SaveRoutingListAsync(new RoutingList(0, "Unblock", [], [], [], [], [], [], [], [], []));

        await _scoped.SetRoutingListOriginAsync(new RoutingListOrigin(list, "0f8fad5b-d9cb-469f-a165-70867728950e", "vpn-awg1-office", DateTimeOffset.UnixEpoch));

        Assert.Equal("vpn-awg1-office", Assert.Single(await _user.ListRoutingListOriginsAsync()).Source);
        Assert.Equal("vpn-awg1-office", (await _scoped.GetRoutingListOriginAsync(list))!.Source);
        Assert.Equal("vpn-awg1-office", Assert.Single(await _scoped.ListRoutingListSummariesAsync()).Source);
        Assert.Empty(await _machine.ListRoutingListOriginsAsync());
    }

    [Fact]
    public async Task TheAddressesTheSourcesTookFromServers_LiveWithTheMachine()
    {
        await _scoped.SetSettingAsync(StateKeys.OfferedSourceAddresses, "amneziageo\thttps://geo.example/geoip.dat");

        Assert.Equal("amneziageo\thttps://geo.example/geoip.dat", await _machine.GetSettingAsync(StateKeys.OfferedSourceAddresses));
        Assert.Null(await _user.GetSettingAsync(StateKeys.OfferedSourceAddresses));
    }

    [Fact]
    public async Task GetSettings_MergesMachineAndUser()
    {
        await _scoped.SetSettingAsync("log-level", "trace");
        await _scoped.SetSettingAsync("selected-target", "work");

        var all = await _scoped.GetSettingsAsync();

        Assert.Equal("trace", all["log-level"]);
        Assert.Equal("work", all["selected-target"]);
    }

    [Fact]
    public async Task Config_RoutesToUserStore()
    {
        await _scoped.SaveConfigAsync("srv", "conf");

        Assert.True(await _user.ConfigExistsAsync("srv"));
        Assert.False(await _machine.ConfigExistsAsync("srv"));
    }

    [Fact]
    public async Task SplitLegacy_CopiesGeoAndMachineSettings_Once()
    {
        await _user.SaveGeoSourceAsync(new GeoSource("geosite-1", "geosite", "https://example/geosite", 0));
        await _user.SetSettingAsync("log-level", "warning");
        await _user.SetSettingAsync("selected-target", "keep");

        await MachineMigration.SplitLegacyAsync(_machine, _user, NullLogger.Instance);

        Assert.Single(await _machine.ListGeoSourcesAsync());
        Assert.Equal("warning", await _machine.GetSettingAsync("log-level"));
        Assert.Null(await _machine.GetSettingAsync("selected-target"));

        // The marker makes a second run a no-op even after a new legacy source appears.
        await _user.SaveGeoSourceAsync(new GeoSource("geoip-2", "geoip", "https://example/geoip2", 1));
        await MachineMigration.SplitLegacyAsync(_machine, _user, NullLogger.Instance);

        Assert.Single(await _machine.ListGeoSourcesAsync());
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("best")]
    public async Task CompareResolvedTunnelsBeforeUsingFallbacks(string mode)
    {
        var fleet = new FleetControl(new FleetLive());
        fleet.Add("AMS");
        fleet.Add("WAW");
        fleet.SetRole("AMS", TunnelRoles.Primary);
        var rule = new GeoRule(GeoRuleKind.Domain, "github.com");
        RoutingRuleSource[] sources = [new(1, "Work", [rule]), new(2, "Video", [rule])];
        fleet.SetTarget(FleetTargets.Key(1, GeoConfigurator.Format(rule)), RuleRoute.Parse("WAW,block"));
        fleet.SetTarget(FleetTargets.Key(2, GeoConfigurator.Format(rule)), RuleRoute.Parse($"{mode},direct"));

        async Task<IEnumerable<long>> Contributors(string config)
        {
            var share = await fleet.ShareSetAsync(_scoped, config, sources, CancellationToken.None);
            return share.Where(s => s.Matches!.Count > 0).Select(s => s.Id).ToArray();
        }

        Assert.Equal([2L], await Contributors("AMS"));
        Assert.Empty(await Contributors("WAW"));
        Array.Reverse(sources);
        Assert.Equal([2L], await Contributors("AMS"));
        fleet.Remove("AMS");
        Assert.Equal([2L, 1L], await Contributors("WAW"));
        fleet.Remove("WAW");
        var fallback = await fleet.ShareSetAsync(_scoped, "AMS", sources, CancellationToken.None);
        var match = Assert.Single(fallback.SelectMany(s => s.Matches!));
        Assert.Equal(rule with { Role = RouteRole.Block }, match.Effective);

        fleet.SetTarget(FleetTargets.Key(1, GeoConfigurator.Format(rule)), RuleRoute.Parse("WAW,AMS"));
        fleet.SetTarget(FleetTargets.Key(2, GeoConfigurator.Format(rule)), RuleRoute.Parse("AMS,WAW"));
        Assert.Empty(await Contributors("AMS"));
        fleet.Add("AMS");
        Assert.Equal([2L], await Contributors("AMS"));
    }

    [Fact]
    public async Task SetProjectionCombinesRulesSettingsAndSourcesAndKeepsWorkingSetOnFailure()
    {
        await _user.InitializeRoutingSelectionAsync();
        var geo = new GeoConfigurator(_scoped, new WindowsGeoFileStore());
        var work = await geo.ApplyToRoutingListAsync(0, "Work",
            ["block|domain:github.com", "direct|cidr:1.1.1.1/32"]);
        var video = await geo.ApplyToRoutingListAsync(0, "Video",
            ["proxy|domain:github.com", "proxy|domain:api.github.com", "direct|cidr:1.1.1.1/32"]);
        await _scoped.SetRoutingSettingsAsync(new RoutingSettings(work, "10.0.0.0/8", true, "split", false));
        await _scoped.SetRoutingSettingsAsync(new RoutingSettings(video, "example.org", false, "full", true));
        await _user.SetRoutingMembershipAsync([video], true);
        await _user.SetRoutingEnabledAsync(true);

        Task Project(IReadOnlyList<long>? ids = null) => RoutingProjection.ProjectAsync(_scoped, geo,
            new TunnelDutyRoster(), "AMS", NullLogger.Instance, CancellationToken.None, ids);
        await Project();
        var projection = (await _scoped.GetActiveTunnelGeoAsync("AMS"))!;
        var list = projection.AppliedList()!;
        var set = projection.AppliedSet!;
        Assert.True(set.Settings.UseGlobalProxy);
        Assert.True(set.Settings.AllUdp);
        Assert.Contains("example.org", set.Settings.Exclusions);
        Assert.Contains("10.0.0.0/8", set.Settings.Exclusions);
        Assert.Equal(RouteVerdict.Block, NameRules.Of(list).Verdict("github.com"));
        Assert.Equal(RouteVerdict.Proxy, NameRules.Of(list).Verdict("api.github.com"));
        var unfolded = await geo.UnfoldEachAsync(list.Rules);
        var report = await new TargetInspector(list, false, sources: set.Sources, expanded: unfolded)
            .InspectAsync("1.1.1.1", "AMS", new TargetProbes(), CancellationToken.None);
        var origin = Assert.Single(report.Facts, f => f.Kind == "source");
        Assert.Contains("1.1.1.1", origin.Name);
        Assert.Contains("Work", origin.Detail);
        Assert.Contains("Video", origin.Detail);

        await _scoped.SetRoutingSettingsAsync(new RoutingSettings(video, "example.org", false, "split", false));
        await _user.SetRoutingEnabledAsync(false);
        await Project([]);
        Assert.True((await _scoped.GetActiveTunnelGeoAsync("AMS"))!.AppliedSet!.Settings.UseGlobalProxy);
        await _user.SetRoutingEnabledAsync(true);

        var revision = await _scoped.GetActiveRoutingListGenerationAsync("AMS");
        await _scoped.RemoveRoutingListAsync(video);
        await Project([work, video]);
        Assert.Equal("Video", RoutingProjection.Errors(_user)["AMS"]);
        Assert.Equal(revision, await _scoped.GetActiveRoutingListGenerationAsync("AMS"));
        Assert.Equal([work, video], (await _scoped.GetActiveTunnelGeoAsync("AMS"))!.AppliedSet!.Sources.Select(s => s.Id));
        await Project();
        Assert.Empty(RoutingProjection.Errors(_user));
        Assert.Equal(work, Assert.Single((await _scoped.GetActiveTunnelGeoAsync("AMS"))!.AppliedSet!.Sources).Id);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
