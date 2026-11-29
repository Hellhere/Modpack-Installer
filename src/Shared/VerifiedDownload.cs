using System.Net;
using System.Security.Cryptography;

namespace Modpack;

public static class VerifiedDownload
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static bool Matches(string path, long size, string hash)
    {
        path = SafePaths.LocalPath(path);
        if (!File.Exists(path))
            return false;
        using var stream = File.OpenRead(path);
        return stream.Length == size &&
            Convert.ToHexString(SHA512.HashData(stream)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task FetchAsync(ModFile mod, string path, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (!ReleaseManifest.IsAuthorizedDownload(mod.Url) || mod.Size is <= 0 or > 268_435_456 ||
            mod.Sha512?.Length != 128 || !mod.Sha512.All(Uri.IsHexDigit))
            throw new InvalidDataException("The download is missing approved integrity or source information.");
        path = SafePaths.LocalPath(path);
        if (File.Exists(path))
            throw new IOException("The download destination already exists.");
        for (int attempt = 1; ; attempt++)
        {
            bool created = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                using var response = await Client.GetAsync(mod.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != mod.Size)
                    throw new InvalidDataException($"Unexpected size for {mod.Filename}.");
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    created = true;
                    var buffer = new byte[65536];
                    long total = 0;
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    int read;
                    while ((read = await input.ReadAsync(buffer, timeout.Token)) != 0)
                    {
                        total += read;
                        if (total > mod.Size)
                            throw new InvalidDataException($"Download exceeds approved size for {mod.Filename}.");
                        await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                        progress?.Report($"{mod.Filename}  {total * 100 / mod.Size}%  {total / Math.Max(1, timer.Elapsed.TotalSeconds) / 1024:N0} KiB/s");
                    }
                }
                if (!Matches(path, mod.Size, mod.Sha512))
                    throw new InvalidDataException($"Integrity verification failed for {mod.Filename}.");
                return;
            }
            catch (Exception exception) when (attempt < 3 && !cancellationToken.IsCancellationRequested &&
                (exception is HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or OperationCanceledException))
            {
                if (created)
                    File.Delete(path);
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
            catch
            {
                if (created)
                    File.Delete(path);
                throw;
            }
        }
    }
}
