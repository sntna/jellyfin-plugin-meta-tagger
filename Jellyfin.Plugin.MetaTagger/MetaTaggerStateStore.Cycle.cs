namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerStateStore
{
    Task<LedgerCycle> IMetaTaggerStateStore.BeginCycleAsync(bool probeWrite, CancellationToken cancellationToken)
        => BeginCycleAsync(probeWrite, cancellationToken);

    internal Task<LedgerCycle> BeginCycleAsync(bool probeWrite, CancellationToken cancellationToken)
        => LedgerCycle.OpenAsync(this, probeWrite, cancellationToken);

    // Only the cycle can see the mutable queue. Item evaluation shares its records.
    internal sealed class LedgerCycle
    {
        private readonly MetaTaggerStateStore _store;
        private readonly MetaTaggerState _state;
        private readonly List<MetaTaggerStateItem> _pending = [];
        private readonly Dictionary<string, string[]> _unsavedWaitingTags = [];
        private LedgerPosition? _expected;
        private readonly LedgerPosition? _primary;
        private readonly LedgerPosition? _backup;
        private MetaTaggerRunCursor? _cursor;
        private string? _profile;
        private string? _singleItem;
        private bool _ready;

        private LedgerCycle(MetaTaggerStateStore store, MetaTaggerState state, LedgerAccess access, Exception? error)
        {
            _store = store;
            _state = state;
            Access = access;
            Error = error;
            Records = new() { Items = state.Items };
            _expected = store._position;
            if (_expected is null && access == LedgerAccess.Available)
            {
                // Remember both files until the first snapshot repairs or creates the primary.
                _primary = Stat(store.LedgerPath);
                _backup = Stat(BackupPath(store.LedgerPath));
            }
        }

        internal LedgerAccess Access { get; }
        internal Exception? Error { get; }
        internal MetaTaggerState Records { get; }
        internal int Remaining => _cursor is null ? 0 : _cursor.PendingItemIds.Length - _cursor.NextIndex;
        internal IReadOnlyDictionary<string, string[]> WaitingTags => _cursor?.WaitingTags ?? [];
        internal string? Current => Remaining > 0 ? _cursor!.PendingItemIds[_cursor.NextIndex] : _singleItem;

        internal static async Task<LedgerCycle> OpenAsync(MetaTaggerStateStore store, bool probeWrite, CancellationToken cancellationToken)
        {
            await store.BeforeAsync(StoreOperation.LoadLedger, cancellationToken).ConfigureAwait(false);
            await store._stateFileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                MetaTaggerState state;
                try
                {
                    state = await store.LoadLedgerAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    return new LedgerCycle(store, new(), LedgerAccess.Unreadable, error);
                }

                if (probeWrite)
                {
                    try
                    {
                        using var writer = store.AcquireWriteAccess();
                        await store.SaveSnapshotAsync(state, !store._recoveredFromBackup, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        return new LedgerCycle(store, state, LedgerAccess.WriteFailed, error);
                    }
                }

                return new LedgerCycle(store, state, LedgerAccess.Available, null);
            }
            finally
            {
                store._stateFileGate.Release();
            }
        }

        internal async Task StartItemAsync(string itemId, CancellationToken token)
        {
            EnsureNew();
            ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
            _singleItem = itemId;
            await PrepareFileAsync(token).ConfigureAwait(false);
            _ready = true;
        }

        internal async Task StartLibraryAsync(string profile, IReadOnlySet<string> ids, bool restart, CancellationToken token)
        {
            EnsureNew();
            ArgumentException.ThrowIfNullOrWhiteSpace(profile);
            // Replay normalizes profile keys and item IDs. Never persist a queue whose indexes would change on load.
            if (profile != profile.Trim() || ids.Any(id => string.IsNullOrWhiteSpace(id) || id != id.Trim()))
            {
                throw new ArgumentException("Invalid ledger profile or item ID.");
            }
            _profile = profile;
            if (restart || !_state.RunCursors.TryGetValue(profile, out _cursor))
            {
                _cursor = new()
                {
                    PendingItemIds = ids.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray(),
                    WaitingTags = []
                };
                _state.RunCursors[profile] = _cursor;
            }
            else if (_cursor.PendingItemIds.Skip(_cursor.NextIndex).Any(id => !ids.Contains(id)))
            {
                _cursor.PendingItemIds = _cursor.PendingItemIds.Skip(_cursor.NextIndex).Where(ids.Contains).ToArray();
                _cursor.NextIndex = 0;
            }
            else if (_expected is not null)
            {
                _ready = true;
                return;
            }

            await PrepareFileAsync(token).ConfigureAwait(false);
            _ready = true;
        }

        private void EnsureNew()
        {
            if (_profile is not null || _singleItem is not null)
            {
                throw new InvalidOperationException("This ledger cycle has already started.");
            }
        }

        internal void Skip(string itemId)
        {
            Validate(itemId);
            if (_cursor is null) { throw new InvalidOperationException("Only a library cycle can skip items."); }
            _cursor.NextIndex++;
        }

        // Saved with the cursor's next advance, so a cycle cannot resume past the item without them.
        internal void NoteWaitingTags(string itemId, string[] tags)
        {
            if (_cursor is null) { return; }
            (_cursor.WaitingTags ??= [])[itemId] = tags;
            _unsavedWaitingTags[itemId] = tags;
        }

        // Version 0.2.0 saved its cycles without waiting tags. Its queue can also have lost the items it passed.
        // The caller notes what waits on them once.
        internal string[] TakeItemsPassedByVersion020(IEnumerable<string> ids)
        {
            if (_cursor is not { WaitingTags: null }) { return []; }
            _cursor.WaitingTags = [];
            return ids.Except(_cursor.PendingItemIds.Skip(_cursor.NextIndex), StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private void Validate(string itemId)
        {
            if (!_ready || string.IsNullOrWhiteSpace(itemId) || !string.Equals(Current, itemId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Only the current pending item can be committed.");
            }
        }

        internal async Task CommitAsync(MetaTaggerStateItem entry, bool written, CancellationToken token)
        {
            Validate(entry.ItemId);
            if (Access != LedgerAccess.Available)
            {
                if (_cursor is not null) { _cursor.NextIndex++; }
                return;
            }

            // The caller may reuse its mutable result before the next write flushes this batch.
            var record = entry.Copy();
            _pending.Add(record);
            if (written || _singleItem is not null)
            {
                // A failed append may already be durable. Only a fresh load can safely resume.
                _ready = false;
                var advance = _cursor is null ? null : new CursorAdvance(_profile!, _cursor.NextIndex + 1,
                    _unsavedWaitingTags.Count == 0 ? null : _unsavedWaitingTags);
                _expected = await _store.AppendAsync(_expected!, _pending, advance,
                    written ? CancellationToken.None : token).ConfigureAwait(false);
                _pending.Clear();
                _unsavedWaitingTags.Clear();
            }
            _state.Items[record.ItemId] = record;
            if (_cursor is not null) { _cursor.NextIndex++; }
            _ready = _cursor is not null;
        }

        internal Task FinishAsync(bool discardRemaining, CancellationToken token, bool keepOpen = false)
        {
            if (!_ready || _cursor is null) { throw new InvalidOperationException("No active library cycle."); }
            _ready = false;
            if ((Remaining == 0 && !keepOpen) || discardRemaining) { _state.RunCursors.Remove(_profile!); }
            return PrepareFileAsync(token);
        }

        private async Task PrepareFileAsync(CancellationToken token)
        {
            if (Access != LedgerAccess.Available) { return; }
            await _store._stateFileGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var writer = _store.AcquireWriteAccess();
                CheckPosition();
                if (_singleItem is not null && _expected is not null)
                {
                    // Check write access before authorization without rewriting an existing ledger.
                    using var probe = File.Open(_store.LedgerPath, FileMode.Open, FileAccess.Write, FileShare.Read);
                    return;
                }

                await _store.SaveSnapshotAsync(_state, !_store._recoveredFromBackup, token).ConfigureAwait(false);
                _expected = _store._position;
            }
            finally
            {
                _store._stateFileGate.Release();
            }
        }

        private static LedgerPosition? Stat(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.Length, file.LastWriteTimeUtc) : null;
        }

        private void CheckPosition()
        {
            if (!ReferenceEquals(_expected, _store._position)
                || (_expected is not null && !_expected.Matches(new FileInfo(_store.LedgerPath)))
                || (_expected is null && (_primary != Stat(_store.LedgerPath) || _backup != Stat(BackupPath(_store.LedgerPath)))))
            {
                throw new IOException("The tracking ledger changed during the cycle.");
            }
        }
    }
}
