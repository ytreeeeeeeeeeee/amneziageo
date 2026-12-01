namespace AmneziaGeo.Decl;

/// <summary>
/// Per-tunnel geo settings together with their materialized active set.
/// </summary>
public sealed record TunnelGeo(
    string Name,
    bool GeoSplit,
    IReadOnlyList<GeoRule> Rules,
    IReadOnlyList<string> Routes,
    IReadOnlyList<GeoDomain> Domains,
    IReadOnlyList<string> Apps,
    IReadOnlyList<string>? DirectRoutes = null,
    IReadOnlyList<GeoDomain>? DirectDomains = null,
    IReadOnlyList<string>? BlockRoutes = null,
    IReadOnlyList<GeoDomain>? BlockDomains = null,
    AppliedRoutingSet? AppliedSet = null)
{
    /// <summary>Reconstitutes the exact effective list that was committed with this projection.</summary>
    public RoutingList? AppliedList() => AppliedSet is { } set
        ? new RoutingList(set.Settings.ListId, string.Join(", ", set.Sources.Where(s => s.AppliesToTunnel).Select(s => s.Name)), Rules,
            Routes, Domains, Apps, DirectRoutes ?? [], DirectDomains ?? [], set.DirectApps, BlockRoutes ?? [], BlockDomains ?? [])
        : null;
}

/// <summary>Source lists, effective rules and traffic settings captured at projection time.</summary>
public sealed record AppliedRoutingSet(IReadOnlyList<RoutingRuleSource> Sources, IReadOnlyList<GeoRule> Rules,
    IReadOnlyList<string> DirectApps, RoutingSettings Settings);

/// <summary>Rules supplied by a particular list in the applied set.</summary>
public sealed record RoutingRuleSource(long Id, string Name, IReadOnlyList<GeoRule> Rules,
    IReadOnlyList<RoutingRuleMatch>? Matches = null, bool AppliesToTunnel = true)
{
    /// <summary>Whether this is the server's default list applied only to the current tunnel.</summary>
    public bool Automatic { get; init; }
}

/// <summary>The original rule and the action it contributed on this tunnel after resolving destinations.</summary>
public sealed record RoutingRuleMatch(GeoRule Rule, GeoRule Effective);
