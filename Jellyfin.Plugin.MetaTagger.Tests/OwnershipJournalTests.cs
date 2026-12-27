using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed class OwnershipJournalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private string Ledger => Path.Combine(_directory, "meta-tagger-state.json");
    private static CancellationToken Token => CancellationToken.None;

    [Fact]
    public async Task Cycle_DoesNotReplaceALedgerCreatedAfterItStarted()
    {
        using var store = new MetaTaggerStateStore(_directory);
        var cycle = await store.BeginCycleAsync(false, Token);
        await SaveFirstAsync(new MetaTaggerStateStore(_directory));

        await Assert.ThrowsAsync<IOException>(() => cycle.StartItemAsync("other", Token));

        Assert.Equal("second", Next(await store.LoadAsync(Token), "apply"));
    }

    [Fact]
    public async Task Commit_RejectsOutOfOrderItemBeforeWriting()
    {
        using var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AdvanceAsync(store, state, "third"));

        var recovered = await new MetaTaggerStateStore(_directory).LoadAsync(Token);
        Assert.Equal("second", Next(recovered, "apply"));
        Assert.False(recovered.Items.ContainsKey("third"));
    }

    [Theory]
    [InlineData("\u001e42")]
    [InlineData("\0\0")]
    public async Task LoadAsync_IgnoresAnInterruptedFirstAppendToAnImportedLedger(string tail)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Ledger,
            """
            {"schemaVersion":1,"items":{"first":{"itemId":"first","lastAppliedTags":["meta:genre:drama"]}},
            "runCursors":{"apply":{"pendingItemIds":["first","second","third"],"nextIndex":1},
                          "preview":{"pendingItemIds":["other"],"nextIndex":0}}}
            """ + tail);

        var recovered = await new MetaTaggerStateStore(_directory).LoadAsync(Token);

        Assert.Equal(["meta:genre:drama"], recovered.Items["first"].LastAppliedTags);
        Assert.Equal("second", Next(recovered, "apply"));
        Assert.Equal("other", Next(recovered, "preview"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(-1)]
    public async Task Checkpoint_RepairsTornTailBeforeTheNextAppend(int cut)
    {
        var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        var committedLength = (await File.ReadAllBytesAsync(Ledger)).Length;
        await AdvanceAsync(store, state, "second", new string('x', 500));
        using (var stream = File.OpenWrite(Ledger))
        {
            stream.SetLength(cut < 0 ? stream.Length + cut : committedLength + cut);
        }

        var reopened = new MetaTaggerStateStore(_directory);
        var recovered = await reopened.LoadAsync(Token);
        Assert.Equal("second", Next(recovered, "apply"));
        Assert.False(recovered.Items.ContainsKey("second"));
        await AdvanceAsync(reopened, recovered, "second");

        var repaired = await new MetaTaggerStateStore(_directory).LoadAsync(Token);
        Assert.Equal("third", Next(repaired, "apply"));
        Assert.Equal("other", Next(repaired, "preview"));
        Assert.Equal(["meta:genre:drama"], repaired.Items["second"].LastAppliedTags);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_RepairsZeroFilledTailAfterCommittedFrames(bool hasBackup)
    {
        var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        if (hasBackup) { await store.SaveAsync(state, Token); }
        await AdvanceAsync(store, state, "second");
        await AdvanceAsync(store, state, "third");
        AddZeroFilledTail();

        var reopened = new MetaTaggerStateStore(_directory);
        var recovered = await reopened.LoadAsync(Token);
        Assert.Equal(["first", "second", "third"], recovered.Items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["meta:genre:drama"], recovered.Items["third"].LastAppliedTags);
        Assert.Equal("fourth", Next(recovered, "apply"));
        Assert.Equal("other", Next(recovered, "preview"));

        await AdvanceAsync(reopened, recovered, "fourth");
        Assert.Equal((byte)'\n', (await File.ReadAllBytesAsync(Ledger))[^1]);
        var repaired = await new MetaTaggerStateStore(_directory).LoadAsync(Token);
        Assert.Equal(4, repaired.RunCursors["apply"].NextIndex);
        Assert.Equal(["meta:genre:drama"], repaired.Items["fourth"].LastAppliedTags);
        Assert.Equal("other", Next(repaired, "preview"));
    }

    [Fact]
    public async Task DashboardSmoke_ReadTagRecordsMatchesLegacyExport()
    {
        using var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        state.Items["other"] = Record("other");
        await store.SaveAsync(state, Token);

        // Each checkpoint carries only the waiting tags noted since the previous one.
        var claim = await store.BeginCycleAsync(false, Token);
        await claim.StartLibraryAsync("claim", new HashSet<string> { "a", "b", "c", "d" }, false, Token, noteWaitingTags: true);
        claim.NoteWaitingTags(["meta:genre:old"]);
        claim.Skip("a");
        await claim.CommitAsync(Record("b"), true, Token);
        claim.NoteWaitingTags(["meta:genre:older"]);
        claim.Skip("c");
        await claim.CommitAsync(Record("d"), true, Token);
        state = await store.LoadAsync(Token);

        await AdvanceAsync(store, state, "second");
        state.Items["first"].LastAppliedTags = ["meta:genre:animation"];
        var cycle = await store.BeginCycleAsync(false, Token);
        await cycle.StartItemAsync("first", Token);
        await cycle.CommitAsync(state.Items["first"], true, Token);
        AddZeroFilledTail();

        // Export replaces the journal with JSON, so let the smoke reader replay it first.
        using var smoke = await ReadTagRecordsAsync();
        Assert.False(await store.ExportLegacyAsync(Token));
        using var export = JsonDocument.Parse(await File.ReadAllBytesAsync(Ledger));
        AssertMatchesExport("items");
        AssertMatchesExport("runCursors");
        Assert.Equal("""{"a":["meta:genre:old"],"c":["meta:genre:older"]}""", JsonSerializer.Serialize(
            export.RootElement.GetProperty("runCursors").GetProperty("claim").GetProperty("waitingTags")));

        void AssertMatchesExport(string property)
        {
            var expected = export.RootElement.GetProperty(property);
            var actual = smoke.RootElement.GetProperty(property);
            Assert.True(JsonElement.DeepEquals(expected, actual),
                $"{property} differ. Legacy export: {expected}\nSmoke reader: {actual}");
        }
    }

    private async Task<JsonDocument> ReadTagRecordsAsync([CallerFilePath] string source = "")
    {
        var script = Path.Combine(Path.GetDirectoryName(source)!, "..", "scripts", "dashboard-smoke.py");
        var start = new ProcessStartInfo("python3")
        {
            ArgumentList =
            {
                "-I", "-c",
                """
                import json, pathlib, runpy, sys
                read_tag_records = runpy.run_path(sys.argv[1])["read_tag_records"]
                print(json.dumps(read_tag_records(pathlib.Path(sys.argv[2]))))
                """,
                script, Ledger
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var python = Process.Start(start)!;
        var output = python.StandardOutput.ReadToEndAsync();
        var errors = python.StandardError.ReadToEndAsync();
        await python.WaitForExitAsync();
        Assert.True(python.ExitCode == 0, await errors);
        return JsonDocument.Parse(await output);
    }

    [Fact]
    public async Task LegacyExport_PublishesCommittedProgressBeforeAZeroFilledTail()
    {
        var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        await store.SaveAsync(state, Token);
        await AdvanceAsync(store, state, "second");
        AddZeroFilledTail();

        var export = new MetaTaggerStateStore(_directory);
        Assert.False(await export.ExportLegacyAsync(Token));

        var primary = await File.ReadAllBytesAsync(Ledger);
        Assert.Equal(primary, await File.ReadAllBytesAsync(Ledger + ".bak"));
        using var json = JsonDocument.Parse(primary);
        var profiles = json.RootElement.GetProperty("runCursors");
        Assert.Equal(2, profiles.GetProperty("apply").GetProperty("nextIndex").GetInt32());
        Assert.Equal("other", profiles.GetProperty("preview").GetProperty("pendingItemIds")[0].GetString());
        Assert.Equal("meta:genre:drama", json.RootElement.GetProperty("items").GetProperty("second")
            .GetProperty("lastAppliedTags")[0].GetString());
    }

    [Fact]
    public async Task LoadAsync_RejectsNonzeroGarbageBetweenACommittedFrameAndZeroPadding()
    {
        var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        await AdvanceAsync(store, state, "second");
        using (var tail = new FileStream(Ledger, FileMode.Append))
        {
            tail.Write([0, (byte)'x', 0]);
        }

        await Assert.ThrowsAsync<JsonException>(() => new MetaTaggerStateStore(_directory).LoadAsync(Token));
    }

    private void AddZeroFilledTail()
    {
        using var stream = new FileStream(Ledger, FileMode.Append);
        stream.Write(new byte[512]);
    }

    [Fact]
    public async Task LoadAsync_RejectsCorruptCommittedFrameAndRecoversItsBackup()
    {
        var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        await store.SaveAsync(state, Token);
        await AdvanceAsync(store, state, "second");
        var content = await File.ReadAllBytesAsync(Ledger);
        var tagOffset = content.AsSpan().LastIndexOf("meta:genre:drama"u8);
        content[tagOffset] = (byte)'x';
        await File.WriteAllBytesAsync(Ledger, content);

        var reopened = new MetaTaggerStateStore(_directory);
        var recovered = await reopened.LoadAsync(Token);
        Assert.Equal("second", Next(recovered, "apply"));
        Assert.Equal(["meta:genre:drama"], recovered.Items["first"].LastAppliedTags);
        Assert.False(recovered.Items.ContainsKey("second"));
        await AdvanceAsync(reopened, recovered, "second");
        Assert.Equal("third", Next(await new MetaTaggerStateStore(_directory).LoadAsync(Token), "apply"));
    }

    [Fact]
    public async Task LoadAsync_RejectsCorruptCommittedFrameWithoutABackup()
    {
        var store = new MetaTaggerStateStore(_directory);
        var state = await SaveFirstAsync(store);
        await AdvanceAsync(store, state, "second");
        var content = await File.ReadAllBytesAsync(Ledger);
        content[^2] = (byte)'?';
        await File.WriteAllBytesAsync(Ledger, content);

        await Assert.ThrowsAsync<JsonException>(() => new MetaTaggerStateStore(_directory).LoadAsync(Token));
    }

    [Theory]
    [InlineData(true, false, "second")]
    [InlineData(true, true, "third")]
    [InlineData(false, false, "third")]
    [InlineData(false, true, "third")]
    public async Task SaveAsync_InterruptedCompactionKeepsCheckpointReadable(
        bool interruptBackup, bool afterPromotion, string expectedBackupNext)
    {
        var boundary = new InterruptedPromotion();
        var store = new MetaTaggerStateStore(_directory, boundary);
        var state = await SaveFirstAsync(store);
        await store.SaveAsync(state, Token);
        await AdvanceAsync(store, state, "second");
        boundary.Destination = interruptBackup ? Ledger + ".bak" : Ledger;
        boundary.AfterPromotion = afterPromotion;

        var committed = await store.LoadAsync(Token);
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(committed, Token));

        var reopened = new MetaTaggerStateStore(_directory);
        var primary = await reopened.LoadAsync(Token);
        Assert.Equal("third", Next(primary, "apply"));
        Assert.Equal(["meta:genre:drama"], primary.Items["second"].LastAppliedTags);
        File.Delete(Ledger);
        var backup = await reopened.LoadAsync(Token);
        Assert.Equal(expectedBackupNext, Next(backup, "apply"));
        Assert.Equal("other", Next(backup, "preview"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task LegacyExport_CanBeRetriedAfterInterruptedPublication(bool interruptBackup, bool afterPromotion)
    {
        var boundary = new InterruptedPromotion();
        var store = new MetaTaggerStateStore(_directory, boundary);
        var state = await SaveFirstAsync(store);
        await AdvanceAsync(store, state, "second");
        boundary.Destination = interruptBackup ? Ledger + ".bak" : Ledger;
        boundary.AfterPromotion = afterPromotion;

        await Assert.ThrowsAsync<IOException>(() => store.ExportLegacyAsync(Token));

        var reopened = new MetaTaggerStateStore(_directory);
        Assert.Equal("third", Next(await reopened.LoadAsync(Token), "apply"));
        Assert.False(await reopened.ExportLegacyAsync(Token));
        var primary = await File.ReadAllBytesAsync(Ledger);
        Assert.Equal(primary, await File.ReadAllBytesAsync(Ledger + ".bak"));
        using var json = JsonDocument.Parse(primary);
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("runCursors").GetProperty("apply").GetProperty("nextIndex").GetInt32());
        Assert.Equal("meta:genre:drama", json.RootElement.GetProperty("items").GetProperty("second")
            .GetProperty("lastAppliedTags")[0].GetString());
    }

    [Fact]
    public async Task LegacyExport_RefusesToPublishWhileServerOwnsTheWriterLock()
    {
        using var server = MetaTaggerStateStore.OpenServerStore(_directory);
        var state = await SaveFirstAsync(server);
        await AdvanceAsync(server, state, "second");
        var export = new MetaTaggerStateStore(_directory);
        var before = await File.ReadAllBytesAsync(Ledger);

        await Assert.ThrowsAsync<IOException>(() => export.ExportLegacyAsync(Token));
        await Assert.ThrowsAsync<IOException>(() => export.SaveAsync(new(), Token));

        Assert.Equal(before, await File.ReadAllBytesAsync(Ledger));
        server.Dispose();
        Assert.False(await export.ExportLegacyAsync(Token));
        Assert.Equal("third", Next(await export.LoadAsync(Token), "apply"));
    }

    private static async Task<MetaTaggerState> SaveFirstAsync(MetaTaggerStateStore store)
    {
        var state = new MetaTaggerState
        {
            RunCursors =
            {
                ["apply"] = new() { PendingItemIds = ["first", "second", "third", "fourth"], NextIndex = 1 },
                ["preview"] = new() { PendingItemIds = ["other"], NextIndex = 0 }
            },
            Items = { ["first"] = Record("first") }
        };
        await store.SaveAsync(state, Token);
        return state;
    }

    private static async Task AdvanceAsync(
        MetaTaggerStateStore store, MetaTaggerState state, string itemId, string? itemPath = null)
    {
        var cycle = await store.BeginCycleAsync(false, Token);
        await cycle.StartLibraryAsync("apply", state.RunCursors["apply"].PendingItemIds.ToHashSet(), false, Token);
        var record = Record(itemId);
        record.ItemPath = itemPath;
        await cycle.CommitAsync(record, true, Token);
    }

    private static MetaTaggerStateItem Record(string id) => new() { ItemId = id, LastAppliedTags = ["meta:genre:drama"] };

    private sealed class InterruptedPromotion : IMetaTaggerStateFilePromoter
    {
        public string? Destination { get; set; }
        public bool AfterPromotion { get; set; }

        public void Promote(string tempPath, string destinationPath)
        {
            var interrupts = destinationPath == Destination;
            if (interrupts && !AfterPromotion) { throw new IOException(); }
            File.Move(tempPath, destinationPath, overwrite: true);
            if (interrupts) { throw new IOException(); }
        }
    }

    private static string Next(MetaTaggerState state, string profile)
    {
        var cursor = state.RunCursors[profile];
        return cursor.PendingItemIds[cursor.NextIndex];
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
