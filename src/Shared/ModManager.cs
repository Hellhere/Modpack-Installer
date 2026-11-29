using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Modpack;

public enum ModAction { Install, Update, Repair, Uninstall }

public sealed record OwnedMod(ModFile Mod, string ActualFilename, bool InstallerOwned);
public sealed record InstallationRecord(string TransactionId, string ProfileName, string ModsDirectory,
    byte[] SignedManifest, OwnedMod[] Mods);

public sealed class ModManager(MinecraftProfile profile, string dataDirectory, ManifestTrust trust)
{
    public ModManager(MinecraftProfile profile, string dataDirectory, string trustedPublicKey)
        : this(profile, dataDirectory, new ManifestTrust(trustedPublicKey)) { }

    private readonly string state = Path.Combine(dataDirectory, Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(profile.ModsDirectory.ToUpperInvariant()))));

    private string RecordPath => Path.Combine(state, "installation.json");
    private string JournalPath => Path.Combine(state, "transaction.json");

    private sealed record Change(string Filename, ModFile? Before, ModFile? After, bool RestoreUnverifiedBefore);
    private sealed record Journal(string Id, Change[] Changes);

    public InstallationRecord? ReadRecord() =>
        Read<InstallationRecord>(RecordPath) is { Mods.Length: > 0 } installed ? installed : null;

    public void Recover()
    {
        using var operation = Acquire();
        RecoverLocked();
    }

    public async Task<string[]> RunAsync(ModAction action, VerifiedRelease? available,
        Func<string, bool> confirm, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        using var operation = Acquire();
        RecoverLocked();
        EnsureGameClosed();

        var record = ReadRecord();
        if ((action == ModAction.Install) != (record is null))
            throw new InvalidOperationException("The installed state has changed. Refresh and try again.");
        var previous = record is null ? null : trust.Verify(record.SignedManifest);
        var signed = action is ModAction.Repair or ModAction.Uninstall ? record!.SignedManifest
            : available?.SignedDocument ?? throw new InvalidOperationException("No approved release is available.");
        var target = trust.Verify(signed);
        if (action != ModAction.Uninstall && (!profile.Matches(target) ||
            !new MinecraftDiscoveryService().Revalidate(profile)))
            throw new InvalidOperationException("The selected Minecraft profile changed or does not meet the release requirements.");
        if (Version.Parse(target.MinimumInstallerVersion) > new Version(1, 0, 0))
            throw new InvalidOperationException("This release requires a newer installer.");
        if (action == ModAction.Update && (target.CollectionId != previous!.CollectionId ||
            Version.Parse(target.ReleaseVersion) <= Version.Parse(previous.ReleaseVersion)))
            throw new InvalidOperationException("There is no newer approved release for this collection.");

        var directory = SafePaths.LocalPath(profile.ModsDirectory);
        var inventory = Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.jar").Select(path => (Path: SafePaths.LocalPath(path), Metadata: TryReadJar(path))).ToArray()
            : [];
        var desired = action == ModAction.Uninstall ? [] : target.Mods;
        var existing = record?.Mods ?? [];
        var changes = new List<Change>();
        var result = new List<OwnedMod>();
        var warnings = new List<string>();

        foreach (var mod in desired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var old = existing.SingleOrDefault(item => item.Mod.Id == mod.Id);
            var candidates = inventory.Where(item => item.Metadata?.Id == mod.Id ||
                item.Metadata?.Provides.Contains(mod.Id, StringComparer.Ordinal) == true ||
                string.Equals(Path.GetFileName(item.Path), old?.ActualFilename, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(item.Path), mod.Filename, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (candidates.Length > 1)
                throw new InvalidOperationException($"Multiple files conflict with {mod.Id}.");
            var candidate = candidates.SingleOrDefault();
            if (candidate.Path is not null && VerifiedDownload.Matches(candidate.Path, mod.Size, mod.Sha512))
            {
                result.Add(new(mod, Path.GetFileName(candidate.Path), old?.InstallerOwned == true &&
                    old.ActualFilename.Equals(Path.GetFileName(candidate.Path), StringComparison.OrdinalIgnoreCase)));
                continue;
            }

            var oldIsCandidate = old?.InstallerOwned == true && candidate.Path is not null &&
                old.ActualFilename.Equals(Path.GetFileName(candidate.Path), StringComparison.OrdinalIgnoreCase);
            if (candidate.Path is not null && (!oldIsCandidate ||
                (action != ModAction.Repair && !VerifiedDownload.Matches(candidate.Path, old!.Mod.Size, old.Mod.Sha512))))
                throw new InvalidOperationException($"Resolve the conflicting personal or modified file {Path.GetFileName(candidate.Path)} before continuing.");
            var sameName = oldIsCandidate && old!.ActualFilename.Equals(mod.Filename, StringComparison.OrdinalIgnoreCase);
            changes.Add(new(mod.Filename, sameName ? old!.Mod : null, mod, sameName && action == ModAction.Repair));
            result.Add(new(mod, mod.Filename, true));
        }

        foreach (var old in existing.Where(item => item.InstallerOwned))
        {
            if (result.Any(item => item.ActualFilename.Equals(old.ActualFilename, StringComparison.OrdinalIgnoreCase)))
                continue;
            var path = InMods(old.ActualFilename);
            if (!File.Exists(path))
                continue;
            if (!VerifiedDownload.Matches(path, old.Mod.Size, old.Mod.Sha512))
            {
                warnings.Add($"Preserved modified file {old.ActualFilename}.");
                continue;
            }
            if (inventory.Any(item => item.Metadata?.Id != old.Mod.Id &&
                item.Metadata?.Dependencies.ContainsKey(old.Mod.Id) == true &&
                !existing.Any(owned => owned.InstallerOwned && owned.ActualFilename.Equals(
                    Path.GetFileName(item.Path), StringComparison.OrdinalIgnoreCase))))
            {
                warnings.Add($"Preserved {old.ActualFilename} because another installed mod depends on it.");
                continue;
            }
            changes.Add(new(old.ActualFilename, old.Mod, null, false));
        }

        var preview = $"{action} release {target.ReleaseVersion}?\n\n" +
            string.Join("\n", changes.Select(change => change.After is null ? $"Remove {change.Filename}" :
                change.Before is null ? $"Add {change.Filename}" : $"Replace {change.Filename}").Concat(warnings));
        if (action == ModAction.Uninstall)
            preview += "\n\nOpening worlds after removing content mods can permanently remove world content.";
        if (!confirm(preview))
            throw new OperationCanceledException();

        var id = Guid.NewGuid().ToString("N");
        var transaction = new Journal(id, changes.ToArray());
        var work = Work(id);
        Directory.CreateDirectory(work);
        try
        {
            var downloads = changes.Where(change => change.After is not null).ToArray();
            for (int i = 0; i < downloads.Length; i++)
            {
                var change = downloads[i];
                progress?.Report($"Downloading {i + 1} of {downloads.Length}: {change.Filename}");
                await VerifiedDownload.FetchAsync(change.After!, Stage(id, change.Filename), progress, cancellationToken);
                var metadata = JarMetadata.Read(Stage(id, change.Filename));
                if (metadata?.Id != change.After!.Id || metadata.Version != change.After.Version || metadata.Environment == "server")
                    throw new InvalidDataException($"Fabric metadata differs from the approved release for {change.Filename}.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureGameClosed();
            Directory.CreateDirectory(directory);
            foreach (var change in changes)
            {
                var path = InMods(change.Filename);
                if (change.Before is null)
                {
                    if (File.Exists(path))
                        throw new IOException($"A new file appeared at {change.Filename}.");
                }
                else
                {
                    if (!change.RestoreUnverifiedBefore && !VerifiedDownload.Matches(path, change.Before.Size, change.Before.Sha512))
                        throw new IOException($"The file changed after confirmation: {change.Filename}.");
                    File.Copy(path, Backup(id, change.Filename));
                }
            }

            Write(JournalPath, transaction);
            foreach (var change in changes)
            {
                var path = InMods(change.Filename);
                if (change.Before is null && File.Exists(path))
                    throw new IOException($"A new file appeared at {change.Filename}.");
                if (change.Before is not null && !SameContents(path, Backup(id, change.Filename)))
                    throw new IOException($"The file changed after backup: {change.Filename}.");
                if (change.After is null)
                    File.Delete(path);
                else
                    CopyIntoMods(Stage(id, change.Filename), path, change.Before is not null, id);
            }

            foreach (var item in result)
                if (!VerifiedDownload.Matches(InMods(item.ActualFilename), item.Mod.Size, item.Mod.Sha512))
                    throw new IOException($"Final verification failed for {item.ActualFilename}.");
            Write(RecordPath, new InstallationRecord(id, profile.Name, directory, signed, result.ToArray()));
            File.Delete(JournalPath);
        }
        catch
        {
            if (File.Exists(JournalPath))
                RecoverLocked();
            throw;
        }
        finally
        {
            if (!File.Exists(JournalPath))
                RemoveWork(transaction);
        }
        return warnings.ToArray();
    }

    private void RecoverLocked()
    {
        var journal = Read<Journal>(JournalPath);
        if (journal is null)
            return;
        EnsureGameClosed();
        if (Read<InstallationRecord>(RecordPath)?.TransactionId != journal.Id)
        {
            foreach (var change in journal.Changes.Reverse())
            {
                var path = InMods(change.Filename);
                var backup = Backup(journal.Id, change.Filename);
                if (change.Before is not null && SameContents(path, backup))
                    continue;
                if (File.Exists(path) && (change.After is null ||
                    !VerifiedDownload.Matches(path, change.After.Size, change.After.Sha512)))
                    throw new IOException($"Recovery paused because {change.Filename} has changed independently.");
                if (change.Before is not null)
                    CopyIntoMods(backup, path, overwrite: true, journal.Id);
                else if (File.Exists(path))
                    File.Delete(path);
            }
        }
        File.Delete(JournalPath);
        RemoveWork(journal);
    }

    private T? Read<T>(string path) where T : class
    {
        path = SafePaths.LocalPath(path);
        if (!File.Exists(path))
            return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 4_194_304)
            throw new InvalidDataException("Local installation state exceeds its size limit.");
        return JsonSerializer.Deserialize<T>(stream, ManifestSigning.Json)
            ?? throw new InvalidDataException("Invalid local installation state.");
    }

    private static void Write<T>(string path, T value) =>
        LocalFiles.WriteAtomically(path, JsonSerializer.SerializeToUtf8Bytes(value, ManifestSigning.Json));

    private FileStream Acquire()
    {
        Directory.CreateDirectory(SafePaths.LocalPath(state));
        return new FileStream(SafePaths.LocalPath(Path.Combine(state, "operation.lock")), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    private string InMods(string filename)
    {
        if (!ReleaseManifest.SafeJarName(filename))
            throw new IOException("Invalid managed filename.");
        return SafePaths.LocalPath(Path.Combine(profile.ModsDirectory, filename));
    }

    private string Work(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            throw new IOException("Invalid transaction identifier.");
        return SafePaths.LocalPath(Path.Combine(state, id));
    }

    private string Stage(string id, string filename) => TransactionFile(id, filename, ".download");
    private string Backup(string id, string filename) => TransactionFile(id, filename, ".backup");

    private string TransactionFile(string id, string filename, string extension) =>
        SafePaths.LocalPath(Path.Combine(Work(id), Path.GetFileName(InMods(filename)) + extension));

    private void RemoveWork(Journal journal)
    {
        foreach (var change in journal.Changes)
        {
            File.Delete(Stage(journal.Id, change.Filename));
            File.Delete(Backup(journal.Id, change.Filename));
            if (Directory.Exists(profile.ModsDirectory))
                File.Delete(TemporaryInMods(InMods(change.Filename), journal.Id));
        }
        Directory.Delete(Work(journal.Id), recursive: false);
    }

    private static string TemporaryInMods(string destination, string id) =>
        SafePaths.LocalPath(destination + "." + id + ".tmp");

    private static void CopyIntoMods(string source, string destination, bool overwrite, string id)
    {
        var temporary = TemporaryInMods(destination, id);
        File.Delete(temporary);
        using (var input = File.OpenRead(source))
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, destination, overwrite);
    }

    private static bool SameContents(string first, string second)
    {
        if (!File.Exists(first) || !File.Exists(second))
            return false;
        using var left = File.OpenRead(first);
        using var right = File.OpenRead(second);
        return left.Length == right.Length && SHA512.HashData(left).AsSpan().SequenceEqual(SHA512.HashData(right));
    }

    private static JarMetadata? TryReadJar(string path)
    {
        try { return JarMetadata.Read(path); }
        catch (Exception exception) when (exception is InvalidDataException or JsonException) { return null; }
    }

    private static void EnsureGameClosed()
    {
        var processes = Process.GetProcesses();
        try
        {
            if (processes.Any(process => process.ProcessName is "java" or "javaw" or "Minecraft.Windows"))
                throw new InvalidOperationException("Close Minecraft and other Java applications before modifying mods.");
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }
}
