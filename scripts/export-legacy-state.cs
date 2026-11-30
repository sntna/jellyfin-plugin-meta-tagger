#:project ../Jellyfin.Plugin.MetaTagger/Jellyfin.Plugin.MetaTagger.csproj
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

using System.Text.Json;
using Jellyfin.Plugin.MetaTagger;

if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: dotnet run --file scripts/export-legacy-state.cs -- <existing-plugin-data-directory>");
    return 2;
}

try
{
    using var store = new MetaTaggerStateStore(args[0]);
    var usedBackup = await store.ExportLegacyAsync(CancellationToken.None);
    if (usedBackup)
    {
        Console.Error.WriteLine("The primary ledger was unavailable. Exported the records recovered from its backup.");
    }

    Console.WriteLine("Exported matching schema-v1 meta-tagger-state.json and meta-tagger-state.json.bak.");
    return 0;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
{
    Console.Error.WriteLine($"Export failed. Stop Jellyfin and check the ledger directory. {exception.Message}");
    return 1;
}
