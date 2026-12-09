using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Writes onto a tunnel the share of the selected routing list it carries.
/// </summary>
internal static class RoutingProjection
{
    private sealed class LibraryState
    {
        public readonly SemaphoreSlim Writing = new(1, 1);
        public readonly ConcurrentDictionary<string, string> Errors = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<AmneziaGeo.Dal.SqliteStateStore, LibraryState> Libraries = new();

    internal static Dictionary<string, string> Errors(AmneziaGeo.Dal.SqliteStateStore library) =>
        new(Libraries.GetOrCreateValue(library).Errors, StringComparer.Ordinal);

    /// <summary>
    /// Projects the selected list onto the named tunnel.
    /// </summary>
    public static async Task ProjectAsync(IStateStore store, GeoConfigurator geo, TunnelDutyRoster roster, string config, ILogger logger, CancellationToken ct,
        IReadOnlyList<long>? appliedIds = null)
    {
        if (store is ScopedStateStore scoped)
        {
            var state = Libraries.GetOrCreateValue(scoped.Library);
            await state.Writing.WaitAsync(ct);
            try
            {
                var draft = await BuildSetAsync(scoped, geo, roster, config, appliedIds, ct);
                if (draft is { } ready)
                {
                    try
                    {
                        await scoped.Library.SaveAppliedSetAsync(config, ready.List, ready.Set, ct);
                        if (ready.Set.Sources.FirstOrDefault(source => source.Automatic) is { } automatic)
                        {
                            logger.LogDebug("{Config}: applied automatic server list {List} with {Rules} effective rules",
                                config, automatic.Name, automatic.Matches?.Count ?? 0);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new RoutingSetException(ready.List.Name, ex);
                    }
                }
                else
                {
                    await ProjectFullTunnelAsync(store, config, logger, ct);
                }
                state.Errors.TryRemove(config, out _);
            }
            catch (RoutingSetException ex)
            {
                state.Errors[config] = ex.Lists;
                logger.LogError(ex, "{Config}: could not apply routing lists {Lists}", config, ex.Lists);
                var previous = (await store.GetActiveTunnelGeoAsync(config, ct))?.AppliedSet;
                if (previous is null)
                {
                    throw;
                }
                var limit = await ServerListsOnly.OfAsync(store, config, ct);
                if (limit is not null && previous.Sources.Any(s => s.AppliesToTunnel && !limit.Allows(s.Id)))
                {
                    throw;
                }
            }
            finally
            {
                state.Writing.Release();
            }
            return;
        }

        if (!await ConfigRouting.AllowedAsync(store, config, ct).ConfigureAwait(false))
        {
            await ProjectFullTunnelAsync(store, config, logger, ct);
            return;
        }

        var listId = await ConfigRouting.SelectedListAsync(store, config, ct).ConfigureAwait(false);
        if (listId is null)
        {
            // No list picked: project full tunnel, override config set-geo.
            await ProjectFullTunnelAsync(store, config, logger, ct);
            return;
        }

        var stored = await store.GetRoutingListAsync(listId.Value, ct);
        if (stored is null)
        {
            logger.LogWarning("routing list {Id} no longer exists; until another list is picked, everything goes through the tunnel", listId.Value);
            await ProjectFullTunnelAsync(store, config, logger, ct);
            return;
        }

        // A program the list names stands for what this machine found for it last.
        var list = await AppFinds.ExpandListAsync(store, stored, ct).ConfigureAwait(false);

        // The share of the list this tunnel carries. A machine running one tunnel is given the list itself,
        // and the rules are the ones already expanded into it.
        var share = await roster.ShareAsync(store, config, list.Id, list.Rules, ct).ConfigureAwait(false);
        if (!ReferenceEquals(share, list.Rules))
        {
            logger.LogInformation("{Config} carries {Kept} of the {Total} rule(s) of '{List}'; the rest go where their address or its fallback sends them", config, share.Count, list.Rules.Count, list.Name);
            var projected = await geo.MaterializeDraftAsync([.. share.Select(GeoConfigurator.FormatWithRole)], ct).ConfigureAwait(false);

            // The tunnel ranges of the whole list keep their holes in the direct and blocked ones, whichever tunnel carries them.
            var (_, direct, blocked) = RangeClaims.Settle(list.Routes, projected.DirectRoutes, projected.BlockRoutes);
            list = projected with { Id = list.Id, Name = list.Name, DirectRoutes = direct, BlockRoutes = blocked };
        }

        await store.SaveTunnelProjectionAsync(config, true, list.Routes, list.Domains, list.Apps,
            list.DirectRoutes, list.DirectDomains, list.BlockRoutes, list.BlockDomains, list.Id, ct);
        logger.LogInformation("routing list '{List}' now applies to {Config}: only what it names goes through the tunnel", list.Name, config);
    }

    private sealed class RoutingSetException(string lists, Exception inner) : Exception($"Could not apply routing lists: {lists}", inner)
    {
        public string Lists { get; } = lists;
    }

    internal static async Task<(RoutingList List, AppliedRoutingSet Set)?> BuildSetAsync(ScopedStateStore store,
        GeoConfigurator geo, TunnelDutyRoster roster, string config, IReadOnlyList<long>? appliedIds, CancellationToken ct)
    {
        var saved = await store.Library.GetRoutingSelectionAsync(ct);
        var previous = appliedIds is null ? null : (await store.GetActiveTunnelGeoAsync(config, ct))?.AppliedSet;
        IReadOnlyList<long> ids = appliedIds is null ? (saved.Enabled ? saved.ListIds : [])
            : previous?.Sources.Where(s => !s.Automatic).Select(s => s.Id).ToArray() ?? appliedIds;
        var candidates = ids;
        long? automatic = null;
        if (await ServerListsOnly.OfAsync(store, config, ct) is { } limit)
        {
            ids = ids.Intersect(limit.Lists).ToArray();
            if (ids.Count == 0)
            {
                ids = [limit.Pick];
                automatic = limit.Pick;
            }
        }
        else if ((await ServerOfferStore.ReadAsync(store, config, await store.GetConfigTextAsync(config, ct), ct)).PresetsOnly)
        {
            throw new InvalidOperationException($"{config}: waiting for the server's routing lists");
        }
        else if (!await ConfigRouting.AllowedAsync(store, config, ct))
        {
            ids = [];
        }
        if (ids.Count == 0)
        {
            return null;
        }

        var sources = new List<RoutingRuleSource>(ids.Count);
        var applicable = ids.ToHashSet();
        var settings = new List<RoutingSettings>();
        foreach (var id in candidates.Union(ids))
        {
            var name = previous?.Sources.FirstOrDefault(s => s.Id == id)?.Name ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                var list = await store.GetRoutingListAsync(id, ct) ?? throw new InvalidOperationException("list no longer exists");
                name = list.Name;
                sources.Add(new RoutingRuleSource(id, name, list.Rules, AppliesToTunnel: applicable.Contains(id))
                {
                    Automatic = id == automatic,
                });
                if (applicable.Contains(id) && await store.GetRoutingSettingsAsync(id, ct) is { } policy)
                {
                    settings.Add(policy);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new RoutingSetException(name, ex);
            }
        }

        try
        {
            var share = await roster.ShareSetAsync(store, config, sources, ct);
            var finds = await AppFinds.ReadAsync(store, ct);
            var expanded = share.Select(s => s with
            {
                Matches = s.Matches!.SelectMany(m => AppFinds.ExpandRules([m.Effective], finds)
                    .Select(r => m with { Effective = r })).ToArray(),
            }).ToArray();
            var rules = expanded.SelectMany(s => s.Matches!).Select(m => m.Effective)
                .GroupBy(GeoConfigurator.Format, StringComparer.OrdinalIgnoreCase).Select(g => g.MaxBy(r => r.Role)!);
            var merged = await geo.MaterializeDraftAsync(rules.Select(GeoConfigurator.FormatWithRole).ToArray(), ct);
            var full = settings.Any(s => s.UseGlobalProxy);
            var combined = previous is not null && applicable.SetEquals(previous.Sources.Where(s => s.AppliesToTunnel).Select(s => s.Id))
                ? previous.Settings
                : new RoutingSettings(ids.Min(), string.Join('\n', settings.Select(s => s.Exclusions).Where(s => s.Length != 0)),
                    settings.Any(s => s.AllUdp), full ? "full" : "split", full);
            merged = merged with { Id = combined.ListId, Name = string.Join(", ", expanded.Where(s => s.AppliesToTunnel).Select(s => s.Name)) };
            return (merged, new AppliedRoutingSet(expanded, merged.Rules, merged.DirectApps, combined));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new RoutingSetException(string.Join(", ", sources.Select(s => s.Name)), ex);
        }
    }

    private static async Task ProjectFullTunnelAsync(IStateStore store, string config, ILogger logger, CancellationToken ct)
    {
        // geoSplit=false -> full tunnel via config AllowedIPs.
        await store.SaveTunnelProjectionAsync(config, false, [], [], [], [], [], [], [], null, ct);
        logger.LogInformation("routing rules are off for {Config}: all traffic goes through the tunnel", config);
    }
}
