using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Modpack;

public sealed record MinecraftProfile(string Root, string Id, string Name, string GameDirectory,
    string MinecraftVersion, string Loader, string LoaderVersion, bool DirectSelection = false)
{
    public string ModsDirectory => Path.Combine(GameDirectory, "mods");

    public bool Matches(ReleaseManifest manifest) =>
        MinecraftVersion == manifest.MinecraftVersion && Loader == manifest.Loader &&
        manifest.LoaderVersions.Contains(LoaderVersion, StringComparer.Ordinal);
}

public static class SafePaths
{
    public static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("An absolute local path is required.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows() &&
            (full.StartsWith(@"\\", StringComparison.Ordinal) || full.AsSpan(2).Contains(':')))
            throw new IOException("Network and device paths are unsupported.");
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Filesystem links are unsupported.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }
}

public sealed class MinecraftDiscoveryService
{
    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    public IReadOnlyList<MinecraftProfile> DiscoverSelection(string directory, string standardRoot)
    {
        directory = SafePaths.LocalPath(directory);
        var direct = Discover(directory);
        if (direct.Count > 0)
            return direct;

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };
        var candidates = new List<string>();
        for (var parent = Path.GetDirectoryName(directory); parent is not null; parent = Path.GetDirectoryName(parent))
            if (roots.Add(parent))
                candidates.Add(parent);
        if (roots.Add(standardRoot))
            candidates.Add(standardRoot);

        foreach (var root in candidates)
        {
            var matches = Discover(root).Where(profile =>
                directory.Equals(profile.GameDirectory, StringComparison.OrdinalIgnoreCase) ||
                directory.Equals(profile.ModsDirectory, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 0)
                return matches;
        }
        return DiscoverStandalone(directory) is { } standalone ? [standalone] : [];
    }

    public bool Revalidate(MinecraftProfile profile) => profile.DirectSelection
        ? DiscoverStandalone(profile.GameDirectory) == profile
        : Discover(profile.Root).Contains(profile);

    private static MinecraftProfile? DiscoverStandalone(string directory)
    {
        var game = Path.GetFileName(directory).Equals("mods", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(directory)! : directory;
        var versions = Path.GetDirectoryName(game);
        var id = Path.GetFileName(game);
        if (versions is null || !Path.GetFileName(versions).Equals("versions", StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(id, @"\A[A-Za-z0-9_+-][A-Za-z0-9_.+-]{0,159}\z"))
            return null;
        var root = Path.GetDirectoryName(versions)!;
        try
        {
            var metadata = SafePaths.LocalPath(Path.Combine(game, id + ".json"));
            var jarPath = SafePaths.LocalPath(Path.Combine(game, id + ".jar"));
            if (!File.Exists(metadata) || !File.Exists(jarPath))
                return null;
            using var document = ReadJson(metadata);
            var version = document.RootElement;
            if (Text(version, "id") != id ||
                Text(version, "mainClass") != "net.fabricmc.loader.impl.launch.knot.KnotClient" ||
                !version.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Array)
                return null;
            var coordinates = libraries.EnumerateArray().Select(item => Text(item, "name")?.Split(':'))
                .Where(parts => parts is [ "net.fabricmc", "fabric-loader", _ ])
                .Select(parts => parts![2]).Distinct(StringComparer.Ordinal).ToArray();
            if (coordinates is not [var loaderVersion])
                return null;
            using var jar = ZipFile.OpenRead(jarPath);
            var entry = jar.GetEntry("version.json");
            if (entry is null || entry.Length is <= 0 or > 65536)
                return null;
            using var stream = entry.Open();
            var bytes = new byte[(int)entry.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                return null;
            using var embedded = JsonDocument.Parse(bytes);
            var minecraftVersion = Text(embedded.RootElement, "id");
            if (string.IsNullOrWhiteSpace(minecraftVersion) ||
                (Text(version, "inheritsFrom") is { } parent && parent != minecraftVersion))
                return null;
            SafePaths.LocalPath(Path.Combine(game, "mods"));
            return new(root, id, id, game, minecraftVersion, "fabric", loaderVersion, DirectSelection: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public IReadOnlyList<MinecraftProfile> Discover(string root)
    {
        root = SafePaths.LocalPath(root);
        Dictionary<string, MinecraftProfile> profiles = new(StringComparer.Ordinal);
        foreach (string filename in new[] { "launcher_profiles.json", "launcher_profiles_microsoft_store.json" })
        {
            var path = Path.Combine(root, filename);
            if (!File.Exists(path))
                continue;
            using var config = ReadJson(path);
            if (!config.RootElement.TryGetProperty("profiles", out var entries) ||
                entries.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var entry in entries.EnumerateObject())
            {
                try
                {
                    var id = Text(entry.Value, "lastVersionId");
                    if (id is null || !Regex.IsMatch(id, @"\A[A-Za-z0-9_+-][A-Za-z0-9_.+-]{0,159}\z"))
                        continue;
                    var versionPath = Path.Combine(root, "versions", id, id + ".json");
                    if (!File.Exists(versionPath))
                        continue;
                    using var metadata = ReadJson(versionPath);
                    var version = metadata.RootElement;
                    if (Text(version, "id") != id)
                        continue;
                    var gameDirectory = SafePaths.LocalPath(Text(entry.Value, "gameDir") ?? root);
                    if (!Directory.Exists(gameDirectory))
                        continue;
                    SafePaths.LocalPath(Path.Combine(gameDirectory, "mods"));
                    var minecraft = Text(version, "inheritsFrom") ?? id;
                    if (!Regex.IsMatch(minecraft, @"\A[A-Za-z0-9_+-][A-Za-z0-9_.+-]{0,159}\z"))
                        continue;
                    var loader = "vanilla";
                    var loaderVersion = "";
                    if (version.TryGetProperty("libraries", out var libraries) &&
                        libraries.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var library in libraries.EnumerateArray())
                        {
                            var coordinate = Text(library, "name")?.Split(':');
                            if (coordinate is not { Length: >= 3 })
                                continue;
                            string? detected = (coordinate[0], coordinate[1]) switch
                            {
                                ("net.fabricmc", "fabric-loader") => "fabric",
                                ("net.minecraftforge", "forge") => "forge",
                                ("net.neoforged", "neoforge") => "neoforge",
                                _ => null
                            };
                            if (detected is null)
                                continue;
                            if (loader != "vanilla" && (detected != loader || coordinate[2] != loaderVersion))
                            {
                                loader = "ambiguous";
                                break;
                            }
                            loader = detected;
                            loaderVersion = coordinate[2];
                        }
                    }
                    if (loader == "fabric" && (minecraft == id ||
                        !File.Exists(SafePaths.LocalPath(Path.Combine(root, "versions", minecraft, minecraft + ".json"))) ||
                        !File.Exists(SafePaths.LocalPath(Path.Combine(root, "versions", minecraft, minecraft + ".jar")))))
                        loader = "incomplete";
                    profiles.TryAdd(entry.Name, new(root, entry.Name, Text(entry.Value, "name") ?? entry.Name,
                        gameDirectory, minecraft, loader, loaderVersion));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or JsonException or ArgumentException) { }
            }
        }
        return profiles.Values.ToArray();
    }

    public IReadOnlyList<MinecraftProfile> Search(string directory, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(SafePaths.LocalPath(directory));
        var result = new List<MinecraftProfile>();
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (Path.GetFileName(current).Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    result.AddRange(Discover(current));
                    continue;
                }

                foreach (var child in Directory.EnumerateDirectories(current, "*", new EnumerationOptions
                {
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
                    IgnoreInaccessible = true
                }))
                    pending.Push(child);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return result;
    }

    private static JsonDocument ReadJson(string path)
    {
        using var stream = File.OpenRead(SafePaths.LocalPath(path));
        if (stream.Length > 8_388_608)
            throw new InvalidDataException("Minecraft metadata exceeds the size limit.");
        return JsonDocument.Parse(stream);
    }

    internal static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
