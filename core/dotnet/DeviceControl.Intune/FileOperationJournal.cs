using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceControl.Intune;

/// <summary>
/// Stores before state in a caller-controlled private directory on a local filesystem.
/// Keep entries for as long as their operation IDs can be presented again.
/// </summary>
public sealed class FileOperationJournal : IOperationJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new OrdinalMapConverter(), new OrdinalSetConverter() }
    };

    private readonly string directory;
    private readonly string procFdDirectory;

    public FileOperationJournal(string directory) : this(directory, "/proc/self/fd") { }

    internal FileOperationJournal(string directory, string procFdDirectory)
    {
        this.directory = Path.GetFullPath(directory);
        this.procFdDirectory = procFdDirectory;
    }

    public async Task<bool> TrySaveAsync(OperationSnapshot operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var durableDirectory = new DurableJournalDirectory(directory, procFdDirectory);
        var entry = EntryName(operation.OperationId);
        var claimStream = durableDirectory.TryCreateFile(Path.ChangeExtension(entry, ".claim"));
        if (claimStream is null)
            return false;

        // Retain the claim even if publishing the snapshot fails. A process that
        // encounters an incomplete claim must never treat the ID as reusable.
        await using (claimStream)
            claimStream.Flush(flushToDisk: true);
        var temporary = Guid.NewGuid().ToString("N") + ".tmp";
        var snapshotStream = durableDirectory.TryCreateFile(temporary)
            ?? throw new IOException("The temporary journal file already exists.");
        try
        {
            await using (snapshotStream)
            {
                await JsonSerializer.SerializeAsync(snapshotStream, operation, JsonOptions, ct);
                snapshotStream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            durableDirectory.Publish(temporary, entry);
            durableDirectory.FlushPublication();
            return true;
        }
        finally
        {
            durableDirectory.DeleteTemporary(temporary);
        }
    }

    public async Task<OperationSnapshot?> ReadAsync(Guid operationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var stream = File.OpenRead(Path.Combine(directory, EntryName(operationId)));
            var snapshot = await JsonSerializer.DeserializeAsync<OperationSnapshot>(stream, JsonOptions, ct);
            if (snapshot is null || snapshot.OperationId != operationId)
                throw new InvalidDataException("Operation journal entry does not match its identity.");
            return snapshot;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string EntryName(Guid operationId) => operationId.ToString("N") + ".json";

    private sealed class OrdinalMapConverter : JsonConverter<ImmutableSortedDictionary<string, string>>
    {
        public override ImmutableSortedDictionary<string, string> Read(ref Utf8JsonReader reader,
            Type typeToConvert, JsonSerializerOptions options) =>
            (JsonSerializer.Deserialize<Dictionary<string, string>>(ref reader, options) ??
                throw new JsonException("Missing state map.")).ToImmutableSortedDictionary(StringComparer.Ordinal);

        public override void Write(Utf8JsonWriter writer, ImmutableSortedDictionary<string, string> value,
            JsonSerializerOptions options) => JsonSerializer.Serialize(writer, (IReadOnlyDictionary<string, string>)value, options);
    }

    private sealed class OrdinalSetConverter : JsonConverter<ImmutableSortedSet<string>>
    {
        public override ImmutableSortedSet<string> Read(ref Utf8JsonReader reader,
            Type typeToConvert, JsonSerializerOptions options) =>
            (JsonSerializer.Deserialize<string[]>(ref reader, options) ??
                throw new JsonException("Missing scope tags.")).ToImmutableSortedSet(StringComparer.Ordinal);

        public override void Write(Utf8JsonWriter writer, ImmutableSortedSet<string> value,
            JsonSerializerOptions options) => JsonSerializer.Serialize(writer, (IEnumerable<string>)value, options);
    }
}
