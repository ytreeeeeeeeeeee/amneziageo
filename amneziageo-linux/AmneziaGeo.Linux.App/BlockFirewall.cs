using System.ComponentModel;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// Refuses what this machine sends to the ranges the list blocks. Own nftables table; the rules of other software
/// are never touched.
/// </summary>
internal static class BlockFirewall
{
    /// <summary>
    /// Atomically replaces the blocked ranges and reports whether the new table stands.
    /// </summary>
    public static async Task<bool> ApplyAsync(IReadOnlyList<string> ranges, AgentLog log, CancellationToken ct)
    {
        var path = Path.Combine(AgentPaths.Root, "block.nft");
        try
        {
            await File.WriteAllTextAsync(path, SteeringRules.Refusals(ranges), ct).ConfigureAwait(false);
            var applied = await Shell.RunAsync("nft", ct, "-f", path).ConfigureAwait(false);
            if (applied.ExitCode != 0)
            {
                log.Warn("routing", $"could not replace the blocked ranges: {applied.Output}");
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log.Warn("routing", $"could not replace the blocked ranges: {ex.Message}");
            return false;
        }

        log.Info("routing", $"{ranges.Count} blocked range(s) are refused from the first packet, whatever sends it");
        return true;
    }

    /// <summary>
    /// Drops the table.
    /// </summary>
    public static async Task RemoveAsync(CancellationToken ct)
    {
        try
        {
            await Shell.RunAsync("nft", ct, "delete", "table", "inet", SteeringRules.BlockTable).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
        }
    }
}
