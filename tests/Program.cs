using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Modpack;

if (args is ["sign-dev", var draftPath, var outputDirectory, var privatePath])
{
    var selected = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllBytes(draftPath), ManifestSigning.Json)!;
    using var signingKey = RSA.Create(3072);
    var keyText = signingKey.ExportPkcs8PrivateKeyPem();
    var publicText = signingKey.ExportSubjectPublicKeyInfoPem();
    using (var keyFile = new FileStream(privatePath, FileMode.CreateNew, FileAccess.Write))
        keyFile.Write(Encoding.UTF8.GetBytes(keyText));
    var signed = ManifestSigning.Sign(selected, keyText);
    ManifestSigning.Verify(signed, publicText);
    LocalFiles.WriteAtomically(Path.GetFullPath(Path.Combine(outputDirectory, "current.json")), signed);
    LocalFiles.WriteAtomically(Path.GetFullPath(Path.Combine(outputDirectory, "trusted-development-public.pem")),
        Encoding.UTF8.GetBytes(publicText));
    Console.WriteLine($"Signed and verified development release {selected.ReleaseVersion}.");
    return;
}

using var key = RSA.Create(3072);
var privateKey = key.ExportPkcs8PrivateKeyPem();
var publicKey = key.ExportSubjectPublicKeyInfoPem();
var fixture = Directory.CreateTempSubdirectory("modpack-test-").FullName;
try
{
    var localManifestPath = Path.Combine(fixture, "current.json");
    var localKeyPath = Path.Combine(fixture, "trusted-public.pem");
    var source = new PlayerReleaseSource(localManifestPath, localKeyPath);
    var builtIn = await source.LoadAsync();
    Expect(builtIn.Manifest is { CollectionId: "nini", DisplayName: "Modpack Installer", ReleaseVersion: "1.0.1", Mods.Length: 10 } &&
        builtIn.Manifest.Mods.Any(mod => mod.Id == "all-in-one-veinminer"),
        "Ten authenticated default mods without Administrator");
    File.WriteAllText(localKeyPath, publicKey);
    var older = builtIn.Manifest with { ReleaseVersion = "1.0.0" };
    var olderEnvelope = ManifestSigning.Sign(older, privateKey);
    File.WriteAllBytes(localManifestPath, olderEnvelope);
    Expect((await source.LoadAsync()).Manifest.ReleaseVersion == "1.0.1" &&
        source.Trust.Verify(olderEnvelope).ReleaseVersion == "1.0.0", "Older local release keeps historical trust");
    var newer = builtIn.Manifest with { ReleaseVersion = "1.0.2" };
    File.WriteAllBytes(localManifestPath, ManifestSigning.Sign(newer, privateKey));
    Expect((await source.LoadAsync()).Manifest.ReleaseVersion == "1.0.2", "Newer signed local release takes precedence");
    File.Delete(localManifestPath);
    File.Delete(localKeyPath);
    var root = Path.Combine(fixture, ".minecraft");
    var custom = Path.Combine(root, "versions", "Fabric");
    var versions = Path.Combine(root, "versions");
    var baseVersion = Path.Combine(versions, "26.3");
    var fabric = Path.Combine(versions, "fabric-loader-0.20.1-26.3");
    Directory.CreateDirectory(custom);
    Directory.CreateDirectory(baseVersion);
    Directory.CreateDirectory(fabric);
    File.WriteAllText(Path.Combine(baseVersion, "26.3.json"), """{"id":"26.3"}""");
    File.WriteAllBytes(Path.Combine(baseVersion, "26.3.jar"), []);
    File.WriteAllText(Path.Combine(fabric, "fabric-loader-0.20.1-26.3.json"),
        """{"id":"fabric-loader-0.20.1-26.3","inheritsFrom":"26.3","libraries":[{"name":"net.fabricmc:fabric-loader:0.20.1"}]}""");
    File.WriteAllText(Path.Combine(root, "launcher_profiles.json"), JsonSerializer.Serialize(new
    {
        profiles = new Dictionary<string, object>
        {
            ["default"] = new { name = "Default", lastVersionId = "fabric-loader-0.20.1-26.3" },
            ["custom"] = new { name = "Custom", lastVersionId = "fabric-loader-0.20.1-26.3", gameDir = custom },
            ["alias"] = new { name = "Alias", lastVersionId = "fabric-loader-0.20.1-26.3", gameDir = custom },
            ["vanilla"] = new { name = "Vanilla", lastVersionId = "26.3" },
            ["missing"] = new { name = "Missing", lastVersionId = "nonexistent" }
        }
    }));

    var discovery = new MinecraftDiscoveryService();
    var profiles = discovery.Discover(root);
    Expect(profiles.Count == 4, "Discovery includes installed profiles only");
    Expect(profiles.Single(p => p.Id == "default").ModsDirectory == Path.Combine(root, "mods"), "Default mods path");
    var profile = profiles.Single(p => p.Id == "custom");
    Expect(profile.ModsDirectory == Path.Combine(custom, "mods") &&
        profiles.Single(p => p.Id == "alias").ModsDirectory == profile.ModsDirectory, "Custom and shared mods paths");
    Expect(!Directory.Exists(profile.ModsDirectory) && discovery.Search(fixture, default).Count == 4,
        "Missing mods directory and extended search");
    Expect(discovery.Discover(Path.Combine(fixture, "absent")).Count == 0, "Missing Minecraft root");
    Expect(discovery.DiscoverSelection(profile.ModsDirectory, root).Select(p => p.Id).SequenceEqual(["custom", "alias"]),
        "Selecting nested Fabric mods folder resolves only its launcher profiles");
    Expect(discovery.DiscoverSelection(profile.GameDirectory, root).Count == 2,
        "Selecting nested Fabric game directory resolves its launcher profiles");
    Expect(discovery.DiscoverSelection(Path.Combine(root, "other", "mods"), root).Count == 0,
        "Unrelated mods directory does not redirect to default launcher profile");

    var standaloneRoot = Path.Combine(fixture, "standalone", ".minecraft");
    var standaloneGame = Path.Combine(standaloneRoot, "versions", "Fabric");
    var standaloneMods = Path.Combine(standaloneGame, "mods");
    Directory.CreateDirectory(standaloneMods);
    File.WriteAllText(Path.Combine(standaloneRoot, "launcher_profiles.json"), """{"profiles":{}}""");
    var standaloneMetadata = Path.Combine(standaloneGame, "Fabric.json");
    var standaloneJar = Path.Combine(standaloneGame, "Fabric.jar");
    File.WriteAllText(standaloneMetadata,
        """{"id":"Fabric","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.20.1"}]}""");
    using (var archive = ZipFile.Open(standaloneJar, ZipArchiveMode.Create))
    using (var writer = new StreamWriter(archive.CreateEntry("version.json").Open()))
        writer.Write("""{"id":"26.3"}""");
    var standalone = discovery.DiscoverSelection(standaloneMods, root).Single();
    Expect(standalone is { DirectSelection: true, MinecraftVersion: "26.3", LoaderVersion: "0.20.1" } &&
        standalone.ModsDirectory == standaloneMods && discovery.Revalidate(standalone),
        "Explicit standalone Fabric mods folder uses embedded Minecraft metadata");
    Expect(discovery.Discover(standaloneRoot).Count == 0, "Standalone folder requires an explicit selection");
    File.Delete(standaloneJar);
    Expect(!discovery.Revalidate(standalone), "Standalone profile revalidation rejects a missing client JAR");

    Directory.CreateDirectory(profile.ModsDirectory);
    var personal = Path.Combine(profile.ModsDirectory, "my-copy.jar");
    using (var archive = ZipFile.Open(personal, ZipArchiveMode.Create))
    using (var writer = new StreamWriter(archive.CreateEntry("fabric.mod.json").Open()))
        writer.Write("""{"id":"demo","version":"1","environment":"client"}""");
    var mod = new ModFile("demo", "1", "demo.jar", new Uri("https://cdn.modrinth.com/data/test/demo.jar"),
        new FileInfo(personal).Length, Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(personal))), []);
    var manifest = new ReleaseManifest(1, "test", "Test", "1.0.0", "26.3", "fabric", ["0.20.1"],
        "1.0.0", "", DateTimeOffset.UtcNow, [mod], []);
    Expect(profile.Matches(manifest) && !profiles.Single(p => p.Id == "vanilla").Matches(manifest) &&
        !profile.Matches(manifest with { MinecraftVersion = "26.2" }), "Fabric, version and Vanilla compatibility");
    var signed = ManifestSigning.Sign(manifest, privateKey);
    Expect(ManifestSigning.Verify(signed, publicKey).Mods.Single().Id == "demo", "Manifest verification");
    var payloadTampered = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(signed)!;
    payloadTampered["payload"][0] ^= 1;
    Reject<CryptographicException>(() => ManifestSigning.Verify(
        JsonSerializer.SerializeToUtf8Bytes(payloadTampered), publicKey), "Tampered manifest");
    Reject<JsonException>(() => ManifestSigning.Verify("{"u8, publicKey), "Malformed envelope");
    Reject<InvalidDataException>(() => (manifest with { Mods = [mod with { Filename = "../demo.jar" }] }).Validate(), "Traversal");
    Reject<InvalidDataException>(() => (manifest with { Mods = [mod with { Dependencies = ["missing"] }] }).Validate(), "Missing dependency");
    Reject<InvalidDataException>(() => (manifest with { Mods = [mod with { Url = new Uri("http://cdn.modrinth.com/data/test/demo.jar") }] }).Validate(), "Insecure download");
    Expect(!ReleaseManifest.SafeJarName("NUL.jar") && !ReleaseManifest.SafeJarName(@"other\demo.jar"), "Unsafe filenames");

    var manager = new ModManager(profile, Path.Combine(fixture, "app"), publicKey);
    var release = new VerifiedRelease(manifest, signed);
    await manager.RunAsync(ModAction.Install, release, _ => true, null, default);
    Expect(manager.ReadRecord()?.Mods is [{ InstallerOwned: false }], "Identical personal JAR reused without ownership");
    await manager.RunAsync(ModAction.Repair, null, _ => true, null, default);
    var updated = manifest with { ReleaseVersion = "1.0.1" };
    await manager.RunAsync(ModAction.Update, new(updated, ManifestSigning.Sign(updated, privateKey)), _ => true, null, default);
    Expect(ManifestSigning.Verify(manager.ReadRecord()!.SignedManifest, publicKey).ReleaseVersion == "1.0.1", "Approved update recorded");
    await manager.RunAsync(ModAction.Uninstall, null, _ => true, null, default);
    Expect(File.Exists(personal) && manager.ReadRecord() is null, "Uninstall preserves the player's JAR");
    File.Copy(personal, Path.Combine(profile.ModsDirectory, "duplicate.jar"));
    await RejectAsync<InvalidOperationException>(() => manager.RunAsync(ModAction.Install, release, _ => true, null, default),
        "Duplicate IDs block modifications");

    var state = Directory.GetDirectories(Path.Combine(fixture, "app")).Single();
    using (var gate = new FileStream(Path.Combine(state, "operation.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Reject<IOException>(manager.Recover, "Concurrent installer operation blocked");

    var transactionId = Guid.NewGuid().ToString("N");
    Directory.CreateDirectory(Path.Combine(state, transactionId));
    var interruptedJar = Path.Combine(profile.ModsDirectory, "demo.jar");
    File.Copy(personal, interruptedJar);
    File.WriteAllBytes(Path.Combine(state, "transaction.json"), JsonSerializer.SerializeToUtf8Bytes(new
    {
        Id = transactionId,
        Changes = new[] { new { Filename = "demo.jar", Before = (ModFile?)null, After = mod, RestoreUnverifiedBefore = false } }
    }, ManifestSigning.Json));
    manager.Recover();
    Expect(!File.Exists(interruptedJar) && File.Exists(personal) &&
        !File.Exists(Path.Combine(state, "transaction.json")), "Interrupted transaction rolled back");

    if (args is ["live-download", var path])
    {
        var actual = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllBytes(path), ManifestSigning.Json)!;
        actual.Validate();
        var liveProfile = profiles.Single(p => p.Id == "default");
        var live = new ModManager(liveProfile, Path.Combine(fixture, "live"),
            new ManifestTrust(publicKey, File.ReadAllText("manifests/modpack-default.public.pem")));
        var badMod = actual.Mods[0] with { Sha512 = new string('0', 128) };
        var bad = actual with { Mods = [badMod, .. actual.Mods.Skip(1)] };
        await RejectAsync<InvalidDataException>(() => live.RunAsync(ModAction.Install,
            new(bad, ManifestSigning.Sign(bad, privateKey)), _ => true, null, default), "Tampered download rejected");
        Expect(!Directory.Exists(liveProfile.ModsDirectory), "Failed download left game files untouched");
        var initial = actual with { ReleaseVersion = "1.0.0",
            Mods = actual.Mods.Where(mod => mod.Id != "all-in-one-veinminer").ToArray() };
        await live.RunAsync(ModAction.Install, new(initial, ManifestSigning.Sign(initial, privateKey)), _ => true, null, default);
        await live.RunAsync(ModAction.Update, builtIn, _ => true, null, default);
        Expect(Directory.GetFiles(liveProfile.ModsDirectory, "*.jar").Length == actual.Mods.Length,
            "Authorized downloads and upgrade from nine mods to the authenticated ten-mod default");
        var damaged = Path.Combine(liveProfile.ModsDirectory, actual.Mods[0].Filename);
        File.WriteAllText(damaged, "test corruption");
        await live.RunAsync(ModAction.Repair, null, _ => true, null, default);
        Expect(VerifiedDownload.Matches(damaged, actual.Mods[0].Size, actual.Mods[0].Sha512), "Corrupted download repaired");
        await live.RunAsync(ModAction.Uninstall, null, _ => true, null, default);
        Expect(Directory.GetFiles(liveProfile.ModsDirectory).Length == 0, "Installer-owned files removed");
        var fresh = new ModManager(liveProfile, Path.Combine(fixture, "fresh"), source.Trust);
        await fresh.RunAsync(ModAction.Install, builtIn, _ => true, null, default);
        Expect(fresh.ReadRecord()?.Mods.Length == 10, "Fresh install of all ten built-in mods without local approval");
    }
}
finally
{
    Directory.Delete(fixture, true);
}

static void Expect(bool condition, string name)
{
    if (!condition)
        throw new Exception($"FAIL {name}");
    Console.WriteLine($"PASS {name}");
}

static void Reject<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Expect(true, name); return; }
    Expect(false, name);
}

static async Task RejectAsync<T>(Func<Task> action, string name) where T : Exception
{
    try { await action(); }
    catch (T) { Expect(true, name); return; }
    Expect(false, name);
}
