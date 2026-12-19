using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.MetaTagger;

internal sealed class LedgerLookup(IReadOnlyDictionary<string, MetaTaggerStateItem> items)
{
    // Callers can keep this snapshot after the file gate is released. Never expose its mutable records.
    internal void CopyItemTo(Guid itemId, MetaTaggerState destination)
    {
        var key = itemId.ToString("N");
        if (items.TryGetValue(key, out var entry) && entry is not null)
        {
            destination.Items[key] = entry.Copy();
        }
    }
}

public sealed partial class MetaTaggerStateStore
{
    // The separator cannot occur literally in JSON. A newline ends a committed frame.
    // Keeping the journal in the snapshot file lets one atomic rename compact both.
    private const byte RecordSeparator = 0x1e;
    private const int DigestLength = 32;
    private static readonly JsonSerializerOptions CheckpointJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private string LedgerPath => Path.Combine(_directory, "meta-tagger-state.json");
    private bool _recoveredFromBackup;
    private LedgerPosition? _position;
    private LedgerLookup? _inspectionLedger;

    private sealed record LedgerPosition(long Length, long CommittedLength, DateTime LastWriteUtc)
    {
        public bool Matches(FileInfo file) => file.Exists && file.Length == Length && file.LastWriteTimeUtc == LastWriteUtc;
    }

    private sealed record CursorAdvance(string ProfileKey, int NextIndex);

    private sealed record Checkpoint(long Offset, IReadOnlyList<MetaTaggerStateItem> Records, CursorAdvance? Cursor);

    async Task<LedgerLookup> IMetaTaggerStateStore.LoadForInspectionAsync(CancellationToken cancellationToken)
    {
        await _stateFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = new FileInfo(LedgerPath);
            file.Refresh();
            if (_inspectionLedger is { } cached && _position?.Matches(file) == true)
            {
                return cached;
            }

            _inspectionLedger = null;
            var state = await LoadLedgerAsync(cancellationToken).ConfigureAwait(false);
            var lookup = new LedgerLookup(state.Items);
            // Cache only a primary that still matches the metadata captured before the read.
            if (_position?.Matches(file) == true)
            {
                _inspectionLedger = lookup;
            }

            return lookup;
        }
        finally
        {
            _stateFileGate.Release();
        }
    }

    public async Task<MetaTaggerState> LoadAsync(CancellationToken cancellationToken)
    {
        await _stateFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadLedgerAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stateFileGate.Release();
        }
    }

    private async Task<MetaTaggerState> LoadLedgerAsync(CancellationToken cancellationToken)
    {
        var path = LedgerPath;
        var backup = BackupPath(path);
        if (!File.Exists(path) && !File.Exists(backup))
        {
            _inspectionLedger = null;
            _position = null;
            _recoveredFromBackup = false;
            return new MetaTaggerState();
        }

        try
        {
            var (state, committedLength, length) = await ReadLedgerAsync(path, cancellationToken).ConfigureAwait(false);
            var position = new LedgerPosition(length, committedLength, File.GetLastWriteTimeUtc(path));
            if (_position != position) { _inspectionLedger = null; }
            _position = position;
            _recoveredFromBackup = false;
            return state;
        }
        catch (Exception exception) when (exception is not OperationCanceledException && File.Exists(backup))
        {
            var (state, _, _) = await ReadLedgerAsync(backup, cancellationToken).ConfigureAwait(false);
            _inspectionLedger = null;
            _position = null;
            _recoveredFromBackup = true;
            return state;
        }
    }

    public async Task SaveAsync(MetaTaggerState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        await _stateFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var writer = AcquireWriteAccess();
            await SaveSnapshotAsync(state, createBackup: !_recoveredFromBackup, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stateFileGate.Release();
        }
    }

    private async Task SaveSnapshotAsync(
        MetaTaggerState state, bool createBackup, CancellationToken cancellationToken)
    {
        var path = LedgerPath;
        _inspectionLedger = null;
        await AtomicWriteAsync(path, state, createBackup, cancellationToken).ConfigureAwait(false);
        var snapshot = new FileInfo(path);
        _position = new(snapshot.Length, snapshot.Length, snapshot.LastWriteTimeUtc);
        _recoveredFromBackup = false;
    }

    Task IMetaTaggerStateStore.SaveCheckpointAsync(
        MetaTaggerState state, IReadOnlyList<MetaTaggerStateItem> records, string? profileKey,
        CancellationToken cancellationToken) => SaveCheckpointAsync(state, records, profileKey, cancellationToken);

    internal async Task SaveCheckpointAsync(
        MetaTaggerState state, IReadOnlyList<MetaTaggerStateItem> records, string? profileKey,
        CancellationToken cancellationToken)
    {
        await _stateFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var writer = AcquireWriteAccess();
            _inspectionLedger = null;
            if (_recoveredFromBackup)
            {
                // The first checkpoint after backup recovery repairs the primary in one publication.
                await SaveSnapshotAsync(state, createBackup: false, cancellationToken).ConfigureAwait(false);
                return;
            }

            var path = LedgerPath;
            long committedLength;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                if (_position is not { } position || stream.Length != position.Length
                    || File.GetLastWriteTimeUtc(path) != position.LastWriteUtc)
                {
                    throw new IOException("The tracking ledger changed before its checkpoint could be saved.");
                }

                var cursor = profileKey is null ? null : new CursorAdvance(profileKey, state.RunCursors[profileKey].NextIndex);
                var payload = JsonSerializer.SerializeToUtf8Bytes(
                    new Checkpoint(position.CommittedLength, records, cursor), CheckpointJsonOptions);
                var frame = new byte[1 + DigestLength * 2 + 1 + payload.Length + 1];
                frame[0] = RecordSeparator;
                Convert.TryToHexString(SHA256.HashData(payload), frame.AsSpan(1, DigestLength * 2), out _);
                frame[1 + DigestLength * 2] = (byte)' ';
                payload.CopyTo(frame.AsSpan(2 + DigestLength * 2));
                frame[^1] = (byte)'\n';

                cancellationToken.ThrowIfCancellationRequested();
                if (position.CommittedLength != position.Length)
                {
                    stream.SetLength(position.CommittedLength);
                }

                stream.Position = position.CommittedLength;
                await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                committedLength = stream.Position;
            }

            // Windows can defer the timestamp update until the write handle closes.
            _position = new(committedLength, committedLength, File.GetLastWriteTimeUtc(path));
        }
        finally
        {
            _stateFileGate.Release();
        }
    }

    private static async Task<(MetaTaggerState State, int CommittedLength, int Length)> ReadLedgerAsync(
        string path, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        // An interrupted append can extend the file before writing any data.
        // Keep the physical length for truncation and read only the prefix before that padding.
        ReadOnlySpan<byte> ledger = bytes.AsSpan().TrimEnd((byte)0);
        var offset = ledger.IndexOf(RecordSeparator);
        if (offset < 0)
        {
            offset = ledger.Length;
        }

        var snapshot = ledger[..offset];
        if (snapshot.StartsWith("\uFEFF"u8))
        {
            snapshot = snapshot[3..];
        }
        var state = Normalize(JsonSerializer.Deserialize<MetaTaggerState>(snapshot, JsonOptions));
        while (offset < ledger.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ledger[offset] != RecordSeparator)
            {
                throw new JsonException("The tracking ledger has an invalid checkpoint separator.");
            }

            var frame = ledger[(offset + 1)..];
            var end = frame.IndexOf((byte)'\n');
            if (end < 0)
            {
                // A process can stop during an append. Replay only complete frames.
                break;
            }

            ApplyCheckpoint(state, frame[..end], offset);
            offset += end + 2;
        }

        return (state, offset, bytes.Length);
    }

    private static void ApplyCheckpoint(MetaTaggerState state, ReadOnlySpan<byte> frame, int offset)
    {
        const int separatorIndex = DigestLength * 2;
        if (frame.Length <= separatorIndex || frame[separatorIndex] != (byte)' ')
        {
            throw new JsonException("The tracking ledger has an invalid checkpoint frame.");
        }

        var payload = frame[(separatorIndex + 1)..];
        Span<byte> expected = stackalloc byte[DigestLength * 2];
        Convert.TryToHexString(SHA256.HashData(payload), expected, out _);
        if (!frame[..separatorIndex].SequenceEqual(expected))
        {
            throw new JsonException("The tracking ledger checkpoint checksum does not match.");
        }

        var checkpoint = JsonSerializer.Deserialize<Checkpoint>(payload, CheckpointJsonOptions);
        if (checkpoint?.Offset != offset || checkpoint.Records is not { Count: > 0 }
            || checkpoint.Records.Any(record => string.IsNullOrEmpty(record?.ItemId)))
        {
            throw new JsonException("The tracking ledger has an invalid checkpoint.");
        }

        if (checkpoint.Cursor is { } advance)
        {
            if (advance.ProfileKey is null || !state.RunCursors.TryGetValue(advance.ProfileKey, out var cursor)
                || advance.NextIndex <= cursor.NextIndex || advance.NextIndex > cursor.PendingItemIds.Length
                || !string.Equals(cursor.PendingItemIds[advance.NextIndex - 1], checkpoint.Records[^1].ItemId,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new JsonException("The tracking ledger has an invalid cursor advance.");
            }

            cursor.NextIndex = advance.NextIndex;
        }

        foreach (var record in checkpoint.Records)
        {
            state.Items[record.ItemId] = record;
        }
    }
}
