using System.Globalization;
using AmneziaGeo.Android.Engine;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Android.Ui.Services;

internal sealed partial class AndroidAgentConnection
{
    private readonly SemaphoreSlim _editRouting = new(1, 1);
    private RoutingSelection _routingSelection = new(false, []);
    private IReadOnlyList<RoutingRuleSource> _appliedRoutingSources = [];
    private string? _waitingForLists;
    private (int Count, int Limit)? _routingBudget;
    private IReadOnlyDictionary<string, string>? _routingApplyErrors;

    private void ReportRoutingApplyError(string config, IEnumerable<string> names)
    {
        var lists = string.Join(", ", names);
        if (lists.Length > 0)
        {
            _routingApplyErrors = new Dictionary<string, string>(StringComparer.Ordinal) { [config] = lists };
        }
    }

    private long? FirstEnabledRoutingList => _routingSelection.Enabled && _routingSelection.ListIds.Count > 0
        ? _routingSelection.ListIds[0] : null;

    private async Task RefreshRoutingSelectionAsync() =>
        _routingSelection = await _store.GetRoutingSelectionAsync().ConfigureAwait(false);

    private async Task<ListsLimit?> WaitForServerListsAsync(string config, string text, ServerOffer offer, CancellationToken ct)
    {
        try
        {
            while (offer.PresetsOnly)
            {
                if (await ServerListsOnly.OfAsync(_store, config, text, ct).ConfigureAwait(false) is { } limit)
                {
                    return limit;
                }

                if (_waitingForLists is null)
                {
                    _waitingForLists = config;
                    _log.Info("geo", $"{config}: waiting for the server's routing lists");
                    PushSnapshot();
                }

                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                offer = await _offers.AskAsync(config, text, ct).ConfigureAwait(false);
                await RefreshRoutingSummariesAsync().ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            _waitingForLists = null;
        }
    }

    private IReadOnlyList<long> RoutingIds(string? config, ListsLimit? restriction, out long? automatic, bool savedOnly = false)
    {
        automatic = null;
        var saved = _routingSelection;
        var ids = saved.Enabled || savedOnly ? saved.ListIds : [];
        if (restriction is not null)
        {
            var allowed = ids.Where(id => restriction.Allows(id)).ToArray();
            if (allowed.Length > 0)
            {
                return allowed;
            }

            automatic = restriction.Pick;
            return [restriction.Pick];
        }

        return config is null || ConfigRouting.Allowed(_transports.GetValueOrDefault(config)) ? ids : [];
    }

    private IReadOnlyDictionary<string, long>? AutomaticRoutingLists() => _active && _boundTarget is { } config
        && _appliedRoutingSources.FirstOrDefault(source => source.Automatic) is { } automatic
            ? new Dictionary<string, long>(StringComparer.Ordinal) { [config] = automatic.Id }
            : null;

    private IReadOnlyDictionary<long, string>? RequiredRoutingLists()
    {
        if (!_active || !_routingSelection.Enabled || ShownServerLists is not { } limit)
        {
            return null;
        }

        var selected = _routingSelection.ListIds.Where(id => limit.Allows(id)).Take(2).ToArray();
        return selected.Length == 1 ? new Dictionary<long, string> { [selected[0]] = limit.Config } : null;
    }

    private async Task RemoveFromCatalogueAsync(long id)
    {
        await _editRouting.WaitAsync().ConfigureAwait(false);
        try
        {
            var before = _routingSelection;
            long? replacement = null;
            var restriction = await ServerListsLimitAsync().ConfigureAwait(false);
            var applied = RoutingIds(_boundTarget, restriction, out _);
            var lastRestricted = restriction is not null && applied.Count == 1 && applied[0] == id;
            if (lastRestricted && restriction is not null && before.Enabled && before.ListIds.Contains(id)
                && (await _store.ListRoutingListSummariesAsync().ConfigureAwait(false)).FirstOrDefault(row => row.Id != id) is { } first
                && restriction.Allows(first.Id))
            {
                replacement = first.Id;
            }

            await _store.RemoveRoutingListAsync(id, replacement, CancellationToken.None).ConfigureAwait(false);
            MarkRoutingChanged(id);
            await RefreshRoutingSummariesAsync().ConfigureAwait(false);
            await FinishRoutingEditAsync(before, reconnect: !lastRestricted).ConfigureAwait(false);
        }
        finally
        {
            _editRouting.Release();
        }
    }

    private async Task<IpcAck> EditRoutingSelectionAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        await _editRouting.WaitAsync().ConfigureAwait(false);
        try
        {
            var before = _routingSelection;
            if (args is ["enable"] or ["disable"])
            {
                if (!await _store.SetRoutingEnabledAsync(args[0] == "enable").ConfigureAwait(false))
                {
                    return new IpcAck(false, IpcMessage.Key("Agent_RoutingEmptyCatalogue"));
                }
            }
            else if (args.Count > 1 && args[0] is "use" or "disuse"
                && RoutingListIds.Parse(args.Skip(1).ToArray()) is { } ids && ids.All(id => id > 0))
            {
                var use = args[0] == "use";
                if (!use && before.Enabled && await ServerListsLimitAsync().ConfigureAwait(false) is { } limit)
                {
                    var applied = before.ListIds.Where(id => limit.Allows(id)).ToArray();
                    if (applied.Length > 0 && !applied.Except(ids).Any())
                    {
                        return new IpcAck(false, IpcMessage.Key("Agent_RoutingListsServerOnly", limit.Config));
                    }
                }

                await _store.SetRoutingMembershipAsync(ids, use).ConfigureAwait(false);
            }
            else
            {
                return new IpcAck(false, "expected enable, disable, use <ids> or disuse <ids>");
            }

            await FinishRoutingEditAsync(before).ConfigureAwait(false);
            return Ok();
        }
        finally
        {
            _editRouting.Release();
        }
    }

    private async Task FinishRoutingEditAsync(RoutingSelection before, bool reconnect = true)
    {
        await RefreshRoutingSelectionAsync().ConfigureAwait(false);
        try
        {
            await RefreshRoutingBudgetAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("geo", "the routing set budget could not be estimated; it is checked again at connect: " + ex.Message);
        }

        var after = _routingSelection;
        var changed = before.Enabled != after.Enabled || !before.ListIds.SequenceEqual(after.ListIds);
        if (changed)
        {
            _log.Info("geo", $"routing selection: {(after.Enabled ? "enabled" : "disabled")}, {after.ListIds.Count} list(s)");
        }

        PushSnapshot();
        if (reconnect && changed)
        {
            _connectPreparation.Apply(() =>
            {
                if (_active && _dialWanted && _waitingForLists is null)
                {
                    _ = SetConnectionAsync("connect");
                }
            });
        }
    }

    private async Task<IpcAck> AssignRoutingAsync(IReadOnlyList<string> args)
    {
        if (args is ["none"])
        {
            return await EditRoutingSelectionAsync(["disable"]).ConfigureAwait(false);
        }

        return args is [var id] && long.TryParse(id, CultureInfo.InvariantCulture, out var number) && number > 0
            ? await EditRoutingSelectionAsync(["use", id]).ConfigureAwait(false)
            : Fail();
    }

    private async Task RefreshRoutingBudgetAsync()
    {
        _routingBudget = null;
        if (_selectedTarget is not { } config || (RouteBudget.Relayable && RouterEnabled()))
        {
            return;
        }

        var restriction = await ServerListsOnly.OfAsync(_store, config, _configs.GetValueOrDefault(config), CancellationToken.None)
            .ConfigureAwait(false);
        var ids = RoutingIds(config, restriction, out _, savedOnly: true);
        if (ids.Count < 2)
        {
            return;
        }

        var (list, settings) = await MergeRoutingAsync(await ReadRoutingSourcesAsync(ids, null, CancellationToken.None).ConfigureAwait(false),
            CancellationToken.None).ConfigureAwait(false);
        var exclusions = new List<string>();
        var excludedNames = new List<GeoDomain>();
        SplitExclusions(settings.Exclusions, exclusions, excludedNames);
        var count = SystemRoutes.Tunneled(settings.UseGlobalProxy, list.Routes, [.. list.DirectRoutes, .. exclusions], list.BlockRoutes).Count;
        if (count > RouteBudget.Max)
        {
            var kept = SystemRoutes.Carve([.. list.DirectRoutes, .. exclusions], [], list.BlockRoutes, RouteBudget.Max);
            count = SystemRoutes.Tunneled(settings.UseGlobalProxy, list.Routes, kept, list.BlockRoutes).Count;
        }

        if (count > RouteBudget.Max)
        {
            _routingBudget = (count, RouteBudget.Max);
        }
    }

    private sealed record RoutingSource(RoutingListStamp Stamp, RoutingSettings? Settings, bool Automatic);

    private async Task<IReadOnlyList<RoutingSource>> ReadRoutingSourcesAsync(IReadOnlyList<long> ids, long? automatic, CancellationToken ct)
    {
        var result = new List<RoutingSource>(ids.Count);
        foreach (var id in ids.Order())
        {
            var stamp = await _store.GetRoutingListStampAsync(id, ct).ConfigureAwait(false);
            if (stamp is null)
            {
                var name = _routingSummaries?.FirstOrDefault(row => row.Id == id)?.Name ?? id.ToString(CultureInfo.InvariantCulture);
                throw new InvalidOperationException($"Routing list '{name}' no longer exists");
            }

            var settings = await _store.GetRoutingSettingsAsync(id, ct).ConfigureAwait(false);
            result.Add(new RoutingSource(AppFinds.ExpandStamp(stamp, _appFinds)!, settings, id == automatic));
        }

        return result;
    }

    private async Task<(RoutingList List, RoutingSettings Settings)> MergeRoutingAsync(IReadOnlyList<RoutingSource> sources, CancellationToken ct)
    {
        var id = sources[0].Stamp.Id;
        var settings = sources.Select(source => source.Settings).OfType<RoutingSettings>().ToArray();
        var full = settings.Any(policy => policy.UseGlobalProxy);
        var exclusions = string.Join('\n', settings.Select(policy => policy.Exclusions).Where(value => value.Length > 0));
        var rules = sources.SelectMany(source => source.Stamp.Rules)
            .Where(rule => rule.Kind != GeoRuleKind.App
                || rule.Role == RouteRole.Direct || (rule.Role == RouteRole.Proxy && !full))
            .GroupBy(GeoConfigurator.Format, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MaxBy(rule => rule.Role)!)
            .ToArray();
        var merged = await _geo.MaterializeDraftAsync(rules.Select(GeoConfigurator.FormatWithRole).ToArray(), ct).ConfigureAwait(false);
        return (merged with { Id = id, Name = string.Join(", ", sources.Select(source => source.Stamp.Name)) },
            new RoutingSettings(id, exclusions, settings.Any(policy => policy.AllUdp), full ? "full" : "split", full));
    }
}
