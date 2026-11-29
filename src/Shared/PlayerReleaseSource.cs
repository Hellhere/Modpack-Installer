using System.Security.Cryptography;

namespace Modpack;

public sealed class ManifestTrust(string builtInPublicKey, string? localPublicKey = null)
{
    public ReleaseManifest Verify(ReadOnlySpan<byte> document)
    {
        try
        {
            return ManifestSigning.Verify(document, builtInPublicKey);
        }
        catch (CryptographicException) when (localPublicKey is not null && localPublicKey != builtInPublicKey)
        {
            return ManifestSigning.Verify(document, localPublicKey);
        }
    }
}

public sealed class PlayerReleaseSource(string localManifestPath, string localKeyPath) : IManifestProvider
{
    public ManifestTrust Trust { get; private set; } = new(DefaultKey);

    private static string DefaultKey
    {
        get
        {
            using var reader = new StreamReader(Resource("Modpack.DefaultPublicKey"));
            return reader.ReadToEnd();
        }
    }

    public async Task<VerifiedRelease> LoadAsync(CancellationToken cancellationToken = default)
    {
        using var resource = Resource("Modpack.DefaultManifest");
        var bytes = new byte[checked((int)resource.Length)];
        await resource.ReadExactlyAsync(bytes, cancellationToken);
        var builtInKey = DefaultKey;
        var snapshot = new VerifiedRelease(ManifestSigning.Verify(bytes, builtInKey), bytes);
        var localKey = File.Exists(localKeyPath)
            ? await File.ReadAllTextAsync(SafePaths.LocalPath(localKeyPath), cancellationToken)
            : null;
        Trust = new ManifestTrust(builtInKey, localKey);

        if (localKey is null || !File.Exists(localManifestPath))
            return snapshot;

        var local = await new LocalManifestProvider(localManifestPath, localKey).LoadAsync(cancellationToken);
        return local.Manifest.CollectionId == snapshot.Manifest.CollectionId &&
            Version.Parse(local.Manifest.ReleaseVersion) > Version.Parse(snapshot.Manifest.ReleaseVersion)
            ? local : snapshot;
    }

    private static Stream Resource(string name) =>
        typeof(PlayerReleaseSource).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidOperationException("The built-in release is missing.");
}
