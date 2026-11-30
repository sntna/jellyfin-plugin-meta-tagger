namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerStateStore
{
    private FileStream? _serverWriterLock;
    private bool _disposed;

    internal static MetaTaggerStateStore OpenServerStore(string? directory = null)
    {
        var store = directory is null ? new MetaTaggerStateStore() : new MetaTaggerStateStore(directory);
        // Hold the same lock across the Jellyfin update and the local checkpoint,
        // including idle periods, until Jellyfin shuts down.
        store._serverWriterLock = store.OpenWriterLock();
        return store;
    }

    /// <summary>
    /// Publishes matching schema-v1 JSON files in the stopped server's data directory.
    /// </summary>
    /// <returns>Whether the export recovered the records from the backup.</returns>
    public async Task<bool> ExportLegacyAsync(CancellationToken cancellationToken)
    {
        await _stateFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var writer = OpenWriterLock();
            var path = LedgerPath;
            var backup = BackupPath(path);
            if (!File.Exists(path) && !File.Exists(backup))
            {
                throw new FileNotFoundException("No Meta Tagger tracking ledger was found.", path);
            }

            var state = await LoadLedgerAsync(cancellationToken).ConfigureAwait(false);
            if (state.SchemaVersion != 1)
            {
                throw new InvalidDataException("Only schema-v1 tag records can be exported to Meta Tagger v0.2.0.");
            }

            // Publish the folded backup first. An interrupted export can still be
            // retried from the original primary or from the already readable backup.
            var usedBackup = _recoveredFromBackup;
            await AtomicWriteAsync(backup, state, createBackup: false, cancellationToken).ConfigureAwait(false);
            await SaveSnapshotAsync(state, createBackup: false, cancellationToken).ConfigureAwait(false);
            return usedBackup;
        }
        finally
        {
            _stateFileGate.Release();
        }
    }

    private FileStream? AcquireWriteAccess()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _serverWriterLock is null ? OpenWriterLock() : null;
    }

    private FileStream OpenWriterLock()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Directory.CreateDirectory(_directory);
        // Keep the lock file after closing the handle. Unlinking it would let
        // two processes lock different files at the same path.
        return new FileStream(LedgerPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose()
    {
        _stateFileGate.Wait();
        try
        {
            _disposed = true;
            _serverWriterLock?.Dispose();
        }
        finally
        {
            _stateFileGate.Release();
        }
    }
}
