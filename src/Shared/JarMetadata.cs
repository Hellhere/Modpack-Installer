using System.IO.Compression;
using System.Text.Json;

namespace Modpack;

public sealed record JarMetadata(string Filename, string Id, string Version, string Environment,
    Dictionary<string, string> Dependencies, string[] Provides)
{
    public static JarMetadata? Read(string path)
    {
        using var archive = ZipFile.OpenRead(SafePaths.LocalPath(path));
        var entry = archive.GetEntry("fabric.mod.json");
        if (entry is null)
            return null;
        if (entry.Length is <= 0 or > 262_144)
            throw new InvalidDataException("Fabric metadata is too large.");
        using var stream = entry.Open();
        var data = new byte[(int)entry.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Unexpected Fabric metadata length.");
        using var json = JsonDocument.Parse(data);
        var root = json.RootElement;
        var id = MinecraftDiscoveryService.Text(root, "id") ?? throw new InvalidDataException("Missing mod ID.");
        var version = MinecraftDiscoveryService.Text(root, "version") ?? throw new InvalidDataException("Missing mod version.");
        var dependencies = root.TryGetProperty("depends", out var depends) && depends.ValueKind == JsonValueKind.Object
            ? depends.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.ToString())
            : new Dictionary<string, string>();
        var aliases = root.TryGetProperty("provides", out var provides) && provides.ValueKind == JsonValueKind.Array
            ? provides.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : [];
        return new(Path.GetFileName(path), id, version,
            MinecraftDiscoveryService.Text(root, "environment") ?? "*", dependencies, aliases);
    }
}

public static class LocalFiles
{
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Eclipse Software", "Modpack Installer");

    public static void WriteAtomically(string path, ReadOnlySpan<byte> bytes)
    {
        path = SafePaths.LocalPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
