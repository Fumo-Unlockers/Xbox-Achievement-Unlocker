using System.IO;
using System.IO.Compression;
using Xunit;

public class EventsUpdateServiceTests : IDisposable
{
    private readonly string root;
    private readonly string xauPath;
    private readonly string eventsPath;

    public EventsUpdateServiceTests()
    {
        root = Path.Combine(Path.GetTempPath(), "xau-eventsupdate-" + Guid.NewGuid().ToString("N"));
        xauPath = Path.Combine(root, "XAU");
        eventsPath = Path.Combine(xauPath, "Events");
        Directory.CreateDirectory(eventsPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private string CreateZip(string zipPath, string innerName, string innerContent)
    {
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("Events/" + innerName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(innerContent);
        return zipPath;
    }

    [Fact]
    public void SwapEventsFolder_MovesOldFilesToBackup_AndWritesNewSet()
    {
        File.WriteAllText(Path.Combine(eventsPath, "Data.json"), "old-data");
        File.WriteAllText(Path.Combine(eventsPath, "111.json"), "old-template");
        string metaStaged = Path.Combine(root, "meta.staging.json");
        File.WriteAllText(metaStaged, "{\"Timestamp\":1}");
        string zipPath = CreateZip(Path.Combine(root, "new.zip"), "Data.json", "new-data");

        EventsUpdateService.SwapEventsFolder(eventsPath, xauPath, zipPath, metaStaged);

        Assert.Equal("new-data", File.ReadAllText(Path.Combine(eventsPath, "Data.json")));
        Assert.Equal("{\"Timestamp\":1}", File.ReadAllText(Path.Combine(eventsPath, "meta.json")));
        Assert.Equal("old-data", File.ReadAllText(Path.Combine(eventsPath, "Backup", "Data.json")));
        Assert.Equal("old-template", File.ReadAllText(Path.Combine(eventsPath, "Backup", "111.json")));
    }

    [Fact]
    public void SwapEventsFolder_RestoresPreviousSet_WhenExtractionFails()
    {
        File.WriteAllText(Path.Combine(eventsPath, "Data.json"), "old-data");
        string metaStaged = Path.Combine(root, "meta.staging.json");
        File.WriteAllText(metaStaged, "{\"Timestamp\":1}");
        // A zip whose inner file is valid, but staged meta removed after swap starts ->
        // the meta Move throws and the original set must come back.
        string zipPath = CreateZip(Path.Combine(root, "new.zip"), "Data.json", "new-data");
        File.Delete(metaStaged);

        Assert.Throws<FileNotFoundException>(() =>
            EventsUpdateService.SwapEventsFolder(eventsPath, xauPath, zipPath, metaStaged));

        Assert.Equal("old-data", File.ReadAllText(Path.Combine(eventsPath, "Data.json")));
    }

    [Fact]
    public void ValidateZip_RejectsEmptyArchive()
    {
        string zipPath = Path.Combine(root, "empty.zip");
        using (ZipFile.Open(zipPath, ZipArchiveMode.Create)) { }
        Assert.Throws<InvalidDataException>(() => EventsUpdateService.ValidateZip(zipPath));
    }

    [Fact]
    public void ValidateZip_AcceptsWellFormedArchive()
    {
        string zipPath = CreateZip(Path.Combine(root, "ok.zip"), "Data.json", "x");
        EventsUpdateService.ValidateZip(zipPath);
    }

    [Fact]
    public void RestoreFromBackup_CopiesFilesBack()
    {
        string backup = Path.Combine(eventsPath, "Backup");
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "Data.json"), "restored");
        File.WriteAllText(Path.Combine(eventsPath, "other.json"), "keep");

        EventsUpdateService.RestoreFromBackup(eventsPath);

        Assert.Equal("restored", File.ReadAllText(Path.Combine(eventsPath, "Data.json")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(eventsPath, "other.json")));
    }

    [Fact]
    public void RestoreFromBackup_NoBackupFolder_IsNoOp()
    {
        EventsUpdateService.RestoreFromBackup(eventsPath); // must not throw
    }
}
