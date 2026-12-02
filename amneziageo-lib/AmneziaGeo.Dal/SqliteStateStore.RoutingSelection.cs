using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore
{
    /// <summary>
    /// Initialises multi-list selection, importing the old selection only once.
    /// </summary>
    public async Task InitializeRoutingSelectionAsync(CancellationToken ct = default) =>
        await InitializeRoutingSelectionAsync(await GetSelectedRoutingListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>Initialises selection when the platform kept the old list outside the database.</summary>
    public async Task InitializeRoutingSelectionAsync(long? legacyId, CancellationToken ct = default)
    {
        await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
        using var transaction = lease.Connection.BeginTransaction();
        using var command = lease.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS routing_selection (list_id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS routing_switch (id INTEGER PRIMARY KEY CHECK(id = 1), enabled INTEGER NOT NULL);
            INSERT OR IGNORE INTO routing_selection
                SELECT id FROM routing_lists WHERE id = $old
                AND NOT EXISTS (SELECT 1 FROM routing_switch);
            INSERT OR IGNORE INTO routing_switch VALUES (1, EXISTS(SELECT 1 FROM routing_selection));
            CREATE TRIGGER IF NOT EXISTS routing_selection_first AFTER INSERT ON routing_lists
                WHEN NOT EXISTS (SELECT 1 FROM routing_lists WHERE id <> NEW.id)
                BEGIN INSERT OR IGNORE INTO routing_selection VALUES (NEW.id); END;
            CREATE TRIGGER IF NOT EXISTS routing_selection_removed AFTER DELETE ON routing_lists
                BEGIN DELETE FROM routing_selection WHERE list_id = OLD.id; END;
            CREATE TRIGGER IF NOT EXISTS routing_selection_empty AFTER DELETE ON routing_selection
                WHEN NOT EXISTS (SELECT 1 FROM routing_selection)
                BEGIN UPDATE routing_switch SET enabled = 0 WHERE id = 1; END;
            """;
        command.Parameters.AddWithValue("$old", (object?)legacyId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        transaction.Commit();
    }

    /// <summary>
    /// Reads the switch and saved lists from one consistent database snapshot, in catalogue order.
    /// </summary>
    public async Task<RoutingSelection> GetRoutingSelectionAsync(CancellationToken ct = default)
    {
        await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
        using var command = lease.Connection.CreateCommand();
        command.CommandText = """
            SELECT enabled, (SELECT json_group_array(id) FROM (
                SELECT r.id FROM routing_lists r JOIN routing_selection s ON s.list_id = r.id
                ORDER BY r.sort_order, r.name, r.id))
            FROM routing_switch WHERE id = 1;
            """;
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Missing routing switch");
        }

        return new RoutingSelection(reader.GetBoolean(0), JsonSerializer.Deserialize<long[]>(reader.GetString(1))!);
    }

    /// <summary>
    /// Adds or removes all the given ids in one write, keeping the switch off when the user edits a dormant set.
    /// </summary>
    public async Task SetRoutingMembershipAsync(IReadOnlyList<long> ids, bool use, CancellationToken ct = default)
    {
        await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
        using var command = lease.Connection.CreateCommand();
        command.CommandText = use
            ? "INSERT OR IGNORE INTO routing_selection SELECT id FROM routing_lists WHERE id IN (SELECT value FROM json_each($ids));"
            : "DELETE FROM routing_selection WHERE list_id IN (SELECT value FROM json_each($ids));";
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the home switch. Returns false when enabling needs a list created or imported first.
    /// </summary>
    public async Task<bool> SetRoutingEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
        using var transaction = lease.Connection.BeginTransaction();
        using var command = lease.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO routing_selection
                SELECT id FROM routing_lists WHERE $enabled AND NOT EXISTS (SELECT 1 FROM routing_selection)
                ORDER BY sort_order, name, id LIMIT 1;
            UPDATE routing_switch SET enabled = $enabled AND EXISTS(SELECT 1 FROM routing_selection) WHERE id = 1;
            SELECT enabled FROM routing_switch WHERE id = 1;
            """;
        command.Parameters.AddWithValue("$enabled", enabled);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        transaction.Commit();
        return !enabled || result is 1L;
    }

    /// <summary>Handles a single-list assignment sent by an older Windows UI.</summary>
    public async Task AssignLegacyRoutingListAsync(long? id, CancellationToken ct)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using var ownership = lease.ConfigureAwait(false);
        using var transaction = lease.Connection.BeginTransaction();
        using var command = lease.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM routing_selection;
            INSERT INTO routing_selection SELECT id FROM routing_lists WHERE id = $id;
            UPDATE routing_switch SET enabled = EXISTS(SELECT 1 FROM routing_selection) WHERE id = 1;
            """;
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        transaction.Commit();
    }
}
