using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Answers what each tunnel is on the hook for. One tunnel on a machine holds every duty; a set of them hands
/// the duties out itself.
/// </summary>
internal class TunnelDutyRoster
{
    /// <summary>
    /// The duties of the named tunnel.
    /// </summary>
    public virtual TunnelDuties For(string name)
    {
        return TunnelDuties.Sole;
    }

    /// <summary>
    /// Takes the named tunnel down when its server asks for it; false where the tunnel is the only one and its own
    /// supervisor takes it down.
    /// </summary>
    public virtual bool ServerAskedDown(string name)
    {
        return false;
    }

    /// <summary>
    /// The tunnels a sweep must leave standing alongside the named one.
    /// </summary>
    public virtual IReadOnlyCollection<string> Standing(string name)
    {
        return [name];
    }

    /// <summary>
    /// The rules of a list the named tunnel carries. The only tunnel on a machine carries every one of them bar
    /// the ones addressed to another configuration, which go where their fallback sends them.
    /// </summary>
    public virtual async Task<IReadOnlyList<GeoRule>> ShareAsync(IStateStore store, string name, long listId, IReadOnlyList<GeoRule> rules, CancellationToken ct)
    {
        var targets = FleetTargets.Parse(await store.GetSettingAsync(FleetKeys.Targets, ct).ConfigureAwait(false));
        return Alone(name, listId, rules, targets);
    }

    /// <summary>Resolves competing assignments before cutting out the current tunnel's rules.</summary>
    public virtual async Task<IReadOnlyList<RoutingRuleSource>> ShareSetAsync(IStateStore store, string name,
        IReadOnlyList<RoutingRuleSource> sources, CancellationToken ct)
    {
        var targets = FleetTargets.Parse(await store.GetSettingAsync(FleetKeys.Targets, ct).ConfigureAwait(false));
        var allowed = sources.Where(s => s.AppliesToTunnel).Select(s => s.Id).ToHashSet();
        return ShareSet(name, sources, key => targets.GetValueOrDefault(key, RuleRoute.Default), (id, target) =>
            Resolve(target, name) is { } dest && (dest != name || allowed.Contains(id)) ? dest : null);
    }

    internal static IReadOnlyList<RoutingRuleSource> ShareSet(string name, IReadOnlyList<RoutingRuleSource> sources,
        Func<string, RuleRoute> address, Func<long, RuleTarget, string?> resolve)
    {
        var matches = sources.ToDictionary(source => source.Id, _ => new List<RoutingRuleMatch>());
        var entries = sources.SelectMany(source => source.Rules.Where(rule => source.AppliesToTunnel || rule.Role == RouteRole.Proxy)
            .Select(rule => (source.Id, Rule: rule, source.AppliesToTunnel, source.Automatic)));
        foreach (var group in entries.GroupBy(entry => GeoConfigurator.Format(entry.Rule), StringComparer.OrdinalIgnoreCase))
        {
            var choices = group.Select(entry =>
            {
                var route = address(FleetTargets.Key(entry.Id, GeoConfigurator.Format(entry.Rule)));
                var primary = entry.Rule.Role switch
                {
                    RouteRole.Block => RuleTarget.Block,
                    RouteRole.Direct => RuleTarget.Direct,
                    _ when entry.Automatic => name,
                    _ => resolve(entry.Id, route.Target),
                };
                return (entry.Id, entry.Rule, Primary: primary, route.Fallback, entry.AppliesToTunnel);
            }).Where(c => c.AppliesToTunnel || c.Primary is not (RuleTarget.Block or RuleTarget.Direct)).ToArray();
            var useFallback = choices.All(choice => choice.Primary is null);
            var candidates = choices.Select(choice => (choice.Id, choice.Rule,
                Destination: useFallback ? resolve(choice.Id, choice.Fallback) : choice.Primary)).ToArray();
            var winner = candidates.Select(c => c.Destination).OfType<string>()
                .OrderBy(d => d switch { RuleTarget.Block => 0, RuleTarget.Direct => 1, _ => 2 })
                .ThenBy(d => d, StringComparer.Ordinal).FirstOrDefault();
            if (winner is null || (winner != name && winner is not (RuleTarget.Block or RuleTarget.Direct)))
            {
                continue;
            }
            var role = winner switch
            {
                RuleTarget.Block => RouteRole.Block, RuleTarget.Direct => RouteRole.Direct, _ => RouteRole.Proxy,
            };
            foreach (var candidate in candidates.Where(c => c.Destination == winner))
            {
                matches[candidate.Id].Add(new RoutingRuleMatch(candidate.Rule, candidate.Rule with { Role = role }));
            }
        }
        return sources.Select(source => source with { Matches = matches[source.Id] }).ToArray();
    }

    /// <summary>
    /// The share of the only tunnel on a machine: a rule addressed to another configuration takes its fallback, and
    /// one whose both ends name other configurations leaves the tunnel.
    /// </summary>
    public static IReadOnlyList<GeoRule> Alone(string name, long listId, IReadOnlyList<GeoRule> rules, IReadOnlyDictionary<string, RuleRoute> targets)
    {
        if (targets.Count == 0)
        {
            return rules;
        }

        var share = new List<GeoRule>(rules.Count);
        var moved = false;
        foreach (var rule in rules)
        {
            if (rule.Role != RouteRole.Proxy
                || !targets.TryGetValue(FleetTargets.Key(listId, GeoConfigurator.Format(rule)), out var route))
            {
                share.Add(rule);
                continue;
            }

            var rides = Resolve(route.Target, name) ?? Resolve(route.Fallback, name);
            if (string.Equals(rides, name, StringComparison.Ordinal))
            {
                share.Add(rule);
                continue;
            }

            moved = true;
            if (rides == RuleTarget.Block)
            {
                share.Add(rule with { Role = RouteRole.Block });
            }
            else if (rides == RuleTarget.Direct)
            {
                share.Add(rule with { Role = RouteRole.Direct });
            }
        }

        return moved ? share : rules;
    }

    // One end of a rule on a machine running a single tunnel.
    private static string? Resolve(RuleTarget target, string name)
    {
        return target.Mode switch
        {
            RuleTarget.Block => RuleTarget.Block,
            RuleTarget.Direct => RuleTarget.Direct,
            RuleTarget.Server => string.Equals(target.Name, name, StringComparison.Ordinal) ? name : null,
            _ => name,
        };
    }
}
