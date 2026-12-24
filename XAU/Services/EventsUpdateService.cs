using System.IO;
using System.IO.Compression;

/// <summary>
/// Atomic events-data update: stage the downloads first, then swap the folder, and
/// put the previous set back if anything fails. Extracted from HomeViewModel so the
/// swap/restore semantics are unit-testable without network or UI.
/// </summary>
public static class EventsUpdateService
{
    /// <summary>
    /// Verifies the downloaded zip is a readable archive before anything on disk moves.
    /// A corrupt or partial download must never be allowed to empty the events folder.
    /// </summary>
    public static void ValidateZip(string zipFilePath)
    {
        using var archive = new ZipArchive(File.OpenRead(zipFilePath), ZipArchiveMode.Read);
        if (archive.Entries.Count == 0)
            throw new InvalidDataException("Events.zip contains no entries.");
    }

    /// <summary>
    /// Moves the current top-level events files into Backup, extracts the staged zip over
    /// the XAU folder, and writes the staged meta.json. If anything throws mid-way, the
    /// caller is expected to run <see cref="RestoreFromBackup"/> in its catch block.
    /// </summary>
    public static void SwapEventsFolder(string eventsFolderPath, string xauPath, string zipFilePath, string metaStagedPath)
    {
        string backupFolderPath = Path.Combine(eventsFolderPath, "Backup");
        Directory.CreateDirectory(backupFolderPath);

        // Clear Backup of stale files, then move the current set aside.
        foreach (string file in Directory.GetFiles(backupFolderPath))
            File.Delete(file);
        foreach (string eventFile in Directory.GetFiles(eventsFolderPath))
        {
            // Backup itself lives inside the events folder; leave the directory alone.
            if (Path.GetFileName(eventFile).Equals("Backup", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Move(eventFile, Path.Combine(backupFolderPath, Path.GetFileName(eventFile)), overwrite: true);
        }

        try
        {
            ZipFile.ExtractToDirectory(zipFilePath, xauPath, overwriteFiles: true);
            string metaTarget = Path.Combine(eventsFolderPath, "meta.json");
            if (File.Exists(metaTarget))
                File.Delete(metaTarget);
            File.Move(metaStagedPath, metaTarget);
        }
        catch
        {
            RestoreFromBackup(eventsFolderPath);
            throw;
        }
    }

    /// <summary>
    /// Best-effort restore of the previous events set from Backup. Files that exist at the
    /// destination are overwritten; the Backup copy is left in place so nothing is lost
    /// even if a single move fails mid-loop.
    /// </summary>
    public static void RestoreFromBackup(string eventsFolderPath)
    {
        string backupFolderPath = Path.Combine(eventsFolderPath, "Backup");
        if (!Directory.Exists(backupFolderPath))
            return;
        foreach (string file in Directory.GetFiles(backupFolderPath))
        {
            try
            {
                File.Copy(file, Path.Combine(eventsFolderPath, Path.GetFileName(file)), overwrite: true);
            }
            catch
            {
                // Best effort: keep going so as much as possible comes back.
            }
        }
    }
}
