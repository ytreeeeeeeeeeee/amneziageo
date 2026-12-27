using System.Net;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// The routing rules a connection runs under: the proxy bucket goes through the tunnel, the direct bucket stays
/// off it, the block bucket is refused. Split tunnels only the proxy bucket; otherwise everything but direct goes.
/// </summary>
internal sealed record TunnelRouting(
    bool Split,
    string ListName,
    IReadOnlyList<GeoRule> Rules,
    IReadOnlyList<string> ProxyRoutes,
    IReadOnlyList<GeoDomain> ProxyDomains,
    IReadOnlyList<string> DirectRoutes,
    IReadOnlyList<GeoDomain> DirectDomains,
    IReadOnlyList<string> BlockRoutes,
    IReadOnlyList<GeoDomain> BlockDomains,
    IReadOnlyList<string> TunnelApps,
    bool AllUdp = false)
{
    /// <summary>
    /// No list selected: a full tunnel by the config's own AllowedIPs.
    /// </summary>
    public static TunnelRouting None { get; } = new(false, string.Empty, [], [], [], [], [], [], [], []);

    /// <summary>
    /// The applications the list keeps past a tunnel that carries everything.
    /// </summary>
    public IReadOnlyList<string> DirectApps { get; init; } = [];

    /// <summary>Explicit IPv4 rules and exclusions, merged for nftables interval sets.</summary>
    public IReadOnlyList<string> PriorityCidrs { get; init; } = [];

    public RoutingList? List { get; init; }
    public IReadOnlyList<RoutingRuleSource> Sources { get; init; } = [];
    public IReadOnlyList<RuleUnfold> Expanded { get; init; } = [];
    public IReadOnlyList<GeoDomain> ExcludedDomains { get; init; } = [];
    public IReadOnlyList<Source> Definitions { get; init; } = [];
    public long? AutomaticList { get; init; }

    internal sealed record Source(RoutingListStamp Stamp, RoutingSettings? Settings);

    public bool HasDomainRules => ProxyDomains.Count + DirectDomains.Count + BlockDomains.Count + ExcludedDomains.Count > 0;

    /// <summary>
    /// Whether any bucket carries a rule.
    /// </summary>
    public bool HasRules =>
        ProxyRoutes.Count > 0 || DirectRoutes.Count > 0 || BlockRoutes.Count > 0 || HasDomainRules
        || TunnelApps.Count > 0 || DirectApps.Count > 0;

    /// <summary>
    /// Gets the effective set for a config, including a server's default only for that connection.
    /// </summary>
    public static async Task<(long[] Ids, long? Automatic, bool Waiting)> SelectAsync(
        IStateStore store, string? name, RoutingSelection selection, CancellationToken ct)
    {
        var ids = selection.Enabled ? selection.ListIds.Order().ToArray() : [];
        if (name is null)
        {
            return (ids, null, false);
        }

        if (await ServerListsOnly.OfAsync(store, name, ct).ConfigureAwait(false) is { } limit)
        {
            var allowed = ids.Where(id => limit.Allows(id)).ToArray();
            return allowed.Length == 0 ? ([limit.Pick], limit.Pick, false) : (allowed, null, false);
        }

        var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        if ((await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false)).PresetsOnly)
        {
            return ([], null, true);
        }

        return (await ConfigRouting.AllowedAsync(store, name, ct).ConfigureAwait(false) ? ids : [], null, false);
    }

    public static async Task<Source> ReadAsync(IStateStore store, long id, CancellationToken ct)
    {
        var stamp = await store.GetRoutingListStampAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Routing list #{id} no longer exists.");
        return new Source(stamp, await store.GetRoutingSettingsAsync(id, ct).ConfigureAwait(false));
    }

    public static async Task<TunnelRouting> BuildAsync(IStateStore store, GeoConfigurator geo,
        IReadOnlyList<Source> definitions, long? automatic, CancellationToken ct)
    {
        if (definitions.Count == 0)
        {
            return None;
        }

        var split = !definitions.Any(source => source.Settings?.UseGlobalProxy == true);
        var finds = await AppFinds.ReadAsync(store, ct).ConfigureAwait(false);
        var sources = new List<RoutingRuleSource>(definitions.Count);
        var effective = new List<GeoRule>();
        var exclusions = new List<RuleUnfold>();
        foreach (var source in definitions)
        {
            var rules = AppFinds.ExpandRules(source.Stamp.Rules, finds)
                .Where(rule => rule.Kind != GeoRuleKind.App
                    || rule.Role == RouteRole.Direct || (split && rule.Role == RouteRole.Proxy)).ToArray();
            var extra = Exclusions(source.Settings?.Exclusions).ToArray();
            effective.AddRange(rules);
            exclusions.AddRange(extra);
            sources.Add(new RoutingRuleSource(source.Stamp.Id, source.Stamp.Name,
                [.. rules, .. extra.Select(rule => rule.Rule)]) { Automatic = source.Stamp.Id == automatic });
        }

        var rulesByRole = effective
            .GroupBy(GeoConfigurator.Format, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MaxBy(rule => rule.Role)!).ToArray();
        var list = await geo.MaterializeDraftAsync(rulesByRole.Select(GeoConfigurator.FormatWithRole).ToArray(), ct)
            .ConfigureAwait(false);
        var unfolded = await geo.UnfoldEachAsync(rulesByRole, ct).ConfigureAwait(false);
        var excludedRoutes = exclusions.SelectMany(rule => rule.Routes).Distinct().ToArray();
        var excludedDomains = exclusions.SelectMany(rule => rule.Domains).Distinct().ToArray();
        if (excludedRoutes.Length != 0)
        {
            var blocking = unfolded.Where(rule => rule.Rule.Role == RouteRole.Block).SelectMany(rule => rule.Routes).ToArray();
            var direct = SystemRoutes.Without(excludedRoutes, blocking);
            list = list with
            {
                Routes = SystemRoutes.Without(list.Routes, excludedRoutes),
                DirectRoutes = [.. SystemRoutes.Without(list.DirectRoutes, excludedRoutes), .. direct],
                BlockRoutes = [.. list.BlockRoutes, .. SystemRoutes.Without(excludedRoutes, direct)],
            };
        }

        list = list with { Id = definitions[0].Stamp.Id, Name = string.Join(", ", sources.Select(source => source.Name)) };
        return new TunnelRouting(
            split,
            list.Name,
            list.Rules,
            list.Routes,
            list.Domains,
            list.DirectRoutes,
            list.DirectDomains,
            list.BlockRoutes,
            list.BlockDomains,
            list.Apps,
            definitions.Any(source => source.Settings?.AllUdp == true))
        {
            DirectApps = list.DirectApps,
            PriorityCidrs = SystemRoutes.Without([.. GeoMaterializer.NamedRanges(list.Rules), .. excludedRoutes], []),
            List = list,
            Sources = sources,
            Expanded = [.. unfolded, .. exclusions],
            ExcludedDomains = excludedDomains,
            Definitions = definitions,
            AutomaticList = automatic,
        };
    }

    private static IEnumerable<RuleUnfold> Exclusions(string? value)
    {
        foreach (var token in (value ?? string.Empty).Split([',', ';', '\n', '\r', ' ', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var host = token.Split('/', 2)[0];
            if (IPAddress.TryParse(host, out _))
            {
                if (GeoIpRanges.TryParse(token, out var start, out _, out var bits))
                {
                    var cidr = $"{GeoIpRanges.Format(start)}/{bits}";
                    yield return new RuleUnfold(new GeoRule(GeoRuleKind.Cidr, cidr, RouteRole.Direct), [cidr], []);
                }
            }
            else
            {
                yield return new RuleUnfold(new GeoRule(GeoRuleKind.Domain, token, RouteRole.Direct), [],
                    [new GeoDomain(GeoDomainKind.Domain, token, Named: true)]);
            }
        }
    }
}
