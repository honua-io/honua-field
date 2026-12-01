using Honua.Collect.Core.Field.Forms;
using Honua.Collect.Core.Records;
using Honua.Collect.Core.Storage;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Collect.Spike.Shared;

// Spike fixture only. No server schema or new synchronization implementation.
public sealed class SpikeStore(string directory, Func<Task<string?>>? getKey = null)
{
    private Task<(SqliteRecordStore Inspections, SqliteRecordStore Assets)>? stores;
    private Task<(SqliteRecordStore Inspections, SqliteRecordStore Assets)> StoresAsync() => stores ??= OpenAsync();
    private async Task<(SqliteRecordStore, SqliteRecordStore)> OpenAsync()
    {
        Directory.CreateDirectory(directory);
        var key = getKey is null ? null : await getKey();
        return (new(Path.Combine(directory, "inspections.db"), key), new(Path.Combine(directory, "assets.db"), key));
    }
    public async Task<IReadOnlyList<CollectRecordEntry>> LoadAsync() => await (await StoresAsync()).Inspections.LoadAllAsync();
    public async Task<double[][]> PrepareAssetsAsync(Func<int, Task>? progress = null)
    {
        var assets = (await StoresAsync()).Assets;
        // Batch only fixture preparation; the measured viewport receives the hydrated record store output.
        await assets.SaveAsync(new CollectRecordEntry(new FieldRecord
        {
            RecordId = "asset-0", FormId = "shell-spike-assets",
            Location = new FieldGeoPoint(45.40, -122.85)
        }));
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "assets.db") };
        if (getKey is not null && await getKey() is { } key) builder.Password = key;
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(builder.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE series(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM series WHERE i<49999)
            INSERT OR IGNORE INTO collect_records(record_id,form_id,status,lat,lon,created_utc,values_json,sync_state,failed_attempts,version)
            SELECT 'asset-'||i,form_id,status,45.40+(i/250)*0.0012,-122.85+(i%250)*0.0015,
                   created_utc,values_json,sync_state,failed_attempts,version FROM series,collect_records WHERE record_id='asset-0';
            """;
        await command.ExecuteNonQueryAsync();
        if (progress is not null) await progress(50000);
        var records = await assets.LoadAllAsync();
        return records.Select(x => new[] { x.Record.Location!.Longitude, x.Record.Location.Latitude }).ToArray();
    }
    public async Task<bool> QueueAsync(string name, string notes, string? photoPath = null)
    {
        var session = FormSession.CreateForNewRecord(new FormDefinition
        {
            FormId = "shell-spike-inspection", Name = "Inspection",
            Sections = [new FormSection { SectionId = "details", Label = "Details", Fields = [
                new FormField { FieldId = "name", Label = "Asset name", Type = FormFieldType.Text, Required = true },
                new FormField { FieldId = "notes", Label = "Notes", Type = FormFieldType.Text },
                new FormField { FieldId = "photo_path", Label = "Local photo path", Type = FormFieldType.Text }
            ] }]
        }, Guid.NewGuid().ToString("N"));
        session.SetValue("name", name);
        session.SetValue("notes", notes);
        if (photoPath is not null) session.SetValue("photo_path", photoPath);
        if (!session.MarkReadyToSubmit().IsValid || !session.Submit().IsValid) return false;
        var entry = new CollectRecordEntry(session.Record);
        entry.MarkPending();
        await (await StoresAsync()).Inspections.SaveAsync(entry);
        return true;
    }
}
