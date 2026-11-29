using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Modpack;

public sealed record ModFile(string Id, string Version, string Filename, Uri Url, long Size,
    string Sha512, string[] Dependencies);

public sealed record ReleaseManifest(int SchemaVersion, string CollectionId, string DisplayName,
    string ReleaseVersion, string MinecraftVersion, string Loader, string[] LoaderVersions,
    string MinimumInstallerVersion, string ReleaseNotes, DateTimeOffset ReleasedAt, ModFile[] Mods,
    string[] ObsoleteMods)
{
    public void Validate()
    {
        if (SchemaVersion != 1 || !ValidId(CollectionId) || string.IsNullOrWhiteSpace(DisplayName) ||
            string.IsNullOrWhiteSpace(MinecraftVersion) || Loader != "fabric" ||
            LoaderVersions is not { Length: > 0 } || LoaderVersions.Any(string.IsNullOrWhiteSpace) ||
            !Version.TryParse(ReleaseVersion, out _) || !Version.TryParse(MinimumInstallerVersion, out _) ||
            ReleaseNotes is null || ReleasedAt == default || Mods is not { Length: > 0 and <= 256 } ||
            ObsoleteMods is null || ObsoleteMods.Any(id => !ValidId(id)))
            throw new InvalidDataException("Invalid release header.");

        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in Mods)
        {
            if (mod is null || !ValidId(mod.Id) || !ids.Add(mod.Id) || string.IsNullOrWhiteSpace(mod.Version) ||
                !SafeJarName(mod.Filename) || !names.Add(mod.Filename) ||
                mod.Size is <= 0 or > 268_435_456 || mod.Sha512?.Length != 128 ||
                !mod.Sha512.All(Uri.IsHexDigit) || !IsAuthorizedDownload(mod.Url) ||
                mod.Dependencies is null)
                throw new InvalidDataException("Invalid or duplicate mod entry.");
        }
        foreach (var mod in Mods)
            if (mod.Dependencies.Any(id => id is null || id == mod.Id || !ids.Contains(id)))
                throw new InvalidDataException($"Unresolved dependency for {mod.Id}.");
        if (ObsoleteMods.Any(ids.Contains))
            throw new InvalidDataException("A current mod is marked obsolete.");
    }

    public static bool SafeJarName(string? name) =>
        name is { Length: > 4 and <= 180 } &&
        Regex.IsMatch(name, @"\A[A-Za-z0-9_-][A-Za-z0-9_+(). -]*\.jar\z", RegexOptions.IgnoreCase) &&
        !Regex.IsMatch(name, @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]) *\.", RegexOptions.IgnoreCase);

    private static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 80 } && Regex.IsMatch(id, @"\A[a-z][a-z0-9_-]*\z");

    internal static bool IsAuthorizedDownload(Uri? url) =>
        url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0,
            Fragment.Length: 0, Host: "cdn.modrinth.com" } &&
        url.AbsolutePath.StartsWith("/data/", StringComparison.Ordinal);
}

public interface IManifestProvider
{
    Task<VerifiedRelease> LoadAsync(CancellationToken cancellationToken = default);
}

public sealed record VerifiedRelease(ReleaseManifest Manifest, byte[] SignedDocument);

public sealed class LocalManifestProvider(string path, string trustedPublicKey) : IManifestProvider
{
    public async Task<VerifiedRelease> LoadAsync(CancellationToken cancellationToken = default)
    {
        using var stream = File.OpenRead(SafePaths.LocalPath(path));
        if (stream.Length > ManifestSigning.MaximumEnvelopeSize)
            throw new InvalidDataException("Signed manifest exceeds the size limit.");
        var data = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(data, cancellationToken);
        return new(ManifestSigning.Verify(data, trustedPublicKey), data);
    }
}

public static class ManifestSigning
{
    public const int MaximumEnvelopeSize = 1_048_576;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private sealed record Envelope(byte[] Payload, byte[] Signature);

    public static byte[] Sign(ReleaseManifest manifest, string privateKey)
    {
        manifest.Validate();
        var payload = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        using var key = RSA.Create();
        key.ImportFromPem(privateKey);
        ValidateKey(key);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Envelope(payload,
            key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)), Json);
        if (data.Length > MaximumEnvelopeSize)
            throw new InvalidDataException("Signed manifest exceeds the size limit.");
        return data;
    }

    public static ReleaseManifest Verify(ReadOnlySpan<byte> document, string publicKey)
    {
        if (document.Length > MaximumEnvelopeSize ||
            JsonSerializer.Deserialize<Envelope>(document, Json) is not { Payload.Length: > 0, Signature.Length: > 0 } envelope)
            throw new InvalidDataException("Invalid signed manifest envelope.");

        using var key = RSA.Create();
        if (!publicKey.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a trusted public key.");
        key.ImportFromPem(publicKey);
        ValidateKey(key);
        if (!key.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("The release signature did not match the trusted key.");

        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(envelope.Payload, Json)
            ?? throw new InvalidDataException("Missing release payload.");
        manifest.Validate();
        return manifest;
    }

    private static void ValidateKey(RSA key)
    {
        if (key.KeySize < 3072)
            throw new CryptographicException("A signing key must have at least 3072 bits.");
    }
}
