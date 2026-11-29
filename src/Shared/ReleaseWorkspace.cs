using System.Security.Cryptography;
using System.Text.Json;

namespace Modpack;

public static class ReleaseWorkspace
{
    public static string DirectoryPath => Path.Combine(LocalFiles.DataDirectory, "approved-releases");
    public static string Current => Path.Combine(DirectoryPath, "current.json");
    public static string PublicKey => Path.Combine(LocalFiles.DataDirectory, "trusted-development-public.pem");

    public static void Approve(ReleaseManifest draft, string privateKey)
    {
        var publicKey = File.ReadAllText(SafePaths.LocalPath(PublicKey));
        var signed = ManifestSigning.Sign(draft, privateKey);
        ManifestSigning.Verify(signed, publicKey);
        Directory.CreateDirectory(SafePaths.LocalPath(DirectoryPath));
        using var gate = new FileStream(SafePaths.LocalPath(Path.Combine(DirectoryPath, "approval.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(Current))
        {
            var current = ManifestSigning.Verify(File.ReadAllBytes(Current), publicKey);
            if (current.CollectionId != draft.CollectionId ||
                Version.Parse(draft.ReleaseVersion) <= Version.Parse(current.ReleaseVersion))
                throw new InvalidOperationException("Use a newer release number for the same collection.");
        }
        var history = Path.Combine(DirectoryPath, draft.CollectionId + "-" + Version.Parse(draft.ReleaseVersion) + ".json");
        if (File.Exists(history))
        {
            var prior = ManifestSigning.Verify(File.ReadAllBytes(history), publicKey);
            if (!JsonSerializer.SerializeToUtf8Bytes(prior, ManifestSigning.Json).AsSpan().SequenceEqual(
                JsonSerializer.SerializeToUtf8Bytes(draft, ManifestSigning.Json)))
                throw new InvalidOperationException("A different historical release already uses that version.");
        }
        else
            LocalFiles.WriteAtomically(history, signed);
        LocalFiles.WriteAtomically(Current, signed);
    }

    public static void CreateDevelopmentKey(string privatePath)
    {
        privatePath = SafePaths.LocalPath(privatePath);
        if (File.Exists(PublicKey))
            throw new InvalidOperationException("A trusted development public key already exists.");
        if (!privatePath.EndsWith(".pem", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Save the private key as a .pem file.");
        using var key = RSA.Create(3072);
        using (var file = new FileStream(privatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(file))
            writer.Write(key.ExportPkcs8PrivateKeyPem());
        LocalFiles.WriteAtomically(PublicKey, System.Text.Encoding.UTF8.GetBytes(key.ExportSubjectPublicKeyInfoPem()));
    }
}

public sealed class ModrinthCatalog
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static ModrinthCatalog() => Client.DefaultRequestHeaders.UserAgent.ParseAdd("EclipseSoftware/ModpackInstaller-1.0");

    public async Task<JsonDocument> VersionsAsync(string projectUrl, string minecraft, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(projectUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.Host != "modrinth.com" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is not ["mod", var slug] ||
            slug.Length > 128 || !slug.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            throw new ArgumentException("Enter an official Modrinth mod project URL.");

        var games = Uri.EscapeDataString(JsonSerializer.Serialize(new[] { minecraft }));
        var endpoint = $"https://api.modrinth.com/v2/project/{slug}/version?loaders=%5B%22fabric%22%5D&game_versions={games}";
        using var reply = await Client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        reply.EnsureSuccessStatusCode();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var stream = await reply.Content.ReadAsStreamAsync(timeout.Token);
        using var data = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (data.Length + count > 4_194_304)
                throw new InvalidDataException("Provider response exceeds the size limit.");
            data.Write(buffer, 0, count);
        }
        return JsonDocument.Parse(data.ToArray());
    }
}
