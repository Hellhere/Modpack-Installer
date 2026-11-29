using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Modpack.Administrator;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new AdminWindow();
        MainWindow.Show();
    }
}

internal sealed class AdminWindow : Window
{
    private readonly TextBox draft = Editor();
    private readonly TextBox report = Editor();
    private readonly TextBox project = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly ComboBox catalogFiles = new() { DisplayMemberPath = "Label", Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBox exclusions = new()
    {
        Text = "akashicfinder,bunkerkey,progressionrestrictions,multiplayer-teleportation,nini_audit,all-in-one-veinminer,polymc-reborn,polymer-bundled",
        Margin = new Thickness(0, 4, 0, 8)
    };
    private readonly TextBlock status = DesktopStyle.Label("");
    private readonly TextBlock dashboard = DesktopStyle.Label("");
    private readonly WrapPanel controls = new();

    internal AdminWindow()
    {
        DesktopStyle.Apply(this, "Modpack Installer Administrator", 1000, 760);
        report.IsReadOnly = true;
        var layout = new DockPanel { Margin = new Thickness(24) };
        var header = new StackPanel();
        header.Children.Add(DesktopStyle.Header(this, "Administrator"));
        header.Children.Add(dashboard);
        header.Children.Add(controls);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        DockPanel.SetDock(status, Dock.Bottom);
        layout.Children.Add(status);

        Add("New draft", NewDraft);
        Add("Open draft", OpenDraft);
        Add("Save draft", SaveDraft);
        Add("Validate and compare", Compare);
        Add("Create development key", CreateKey);
        Add("Approve and sign", Approve);
        Add("Restore history as draft", OpenHistory);
        Add("Scan server mods", async () => await ScanAsync());

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Draft manifest", Content = draft });
        var review = new DockPanel();
        var filters = new StackPanel { Margin = new Thickness(12) };
        filters.Children.Add(new TextBlock { Text = "Excluded Fabric IDs (comma separated)" });
        filters.Children.Add(exclusions);
        filters.Children.Add(new TextBlock { Text = "Official Modrinth project URL" });
        filters.Children.Add(project);
        filters.Children.Add(DesktopStyle.Button("Find compatible versions", async (_, _) => await ActAsync(FindVersionsAsync)));
        filters.Children.Add(catalogFiles);
        filters.Children.Add(DesktopStyle.Button("Import selected file into draft", async (_, _) => await ActAsync(ImportAsync)));
        DockPanel.SetDock(filters, Dock.Top);
        review.Children.Add(filters);
        review.Children.Add(report);
        tabs.Items.Add(new TabItem { Header = "Catalog and server review", Content = review });
        layout.Children.Add(tabs);
        Content = layout;
        Loaded += (_, _) => RefreshDashboard();
        draft.TextChanged += (_, _) => RefreshDashboard();
    }

    private static TextBox Editor() => new()
    {
        AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"),
        FontSize = 13, Background = DesktopStyle.Brush("#1B1C20"), Foreground = DesktopStyle.Text,
        CaretBrush = DesktopStyle.Text, Padding = new Thickness(12),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private void Add(string label, Action action) =>
        controls.Children.Add(DesktopStyle.Button(label, async (_, _) => await ActAsync(() =>
        {
            action();
            return Task.CompletedTask;
        })));

    private void Add(string label, Func<Task> action) =>
        controls.Children.Add(DesktopStyle.Button(label, async (_, _) => await ActAsync(action)));

    private async Task ActAsync(Func<Task> action)
    {
        if (!controls.IsEnabled)
            return;
        controls.IsEnabled = false;
        status.Text = "";
        try { await action(); }
        catch (Exception exception)
        {
            status.Foreground = DesktopStyle.Brush("#FFA0A0");
            status.Text = exception.Message;
        }
        finally
        {
            controls.IsEnabled = true;
            RefreshDashboard();
        }
    }

    private void RefreshDashboard()
    {
        string approval;
        try { approval = ReadCurrent() is { } current ? $"Approved {current.ReleaseVersion} · {current.Mods.Length} mods" : "No approved release"; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            approval = "The current release could not be authenticated";
        }
        var draftSummary = "No draft";
        if (draft.Text.Length > 0)
        {
            try
            {
                var candidate = Parse();
                candidate.Validate();
                draftSummary = $"Draft {candidate.ReleaseVersion} · {candidate.Mods.Length} mods · valid";
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                draftSummary = "Draft needs validation";
            }
        }
        dashboard.Text = approval + "  /  " + draftSummary;
    }

    private static ReleaseManifest? ReadCurrent() => File.Exists(ReleaseWorkspace.Current)
        ? ManifestSigning.Verify(File.ReadAllBytes(SafePaths.LocalPath(ReleaseWorkspace.Current)), ReadPublicKey()) : null;

    private static string ReadPublicKey() => File.ReadAllText(SafePaths.LocalPath(ReleaseWorkspace.PublicKey));

    private ReleaseManifest Parse() => JsonSerializer.Deserialize<ReleaseManifest>(draft.Text, ManifestSigning.Json)
        ?? throw new InvalidDataException("Open or create a draft manifest.");

    private void SetDraft(ReleaseManifest manifest) =>
        draft.Text = JsonSerializer.Serialize(manifest, ManifestSigning.Json);

    private static string NextVersion(ReleaseManifest? current)
    {
        if (current is null)
            return "1.0.0";
        var prior = Version.Parse(current.ReleaseVersion);
        return $"{prior.Major}.{prior.Minor}.{checked(Math.Max(0, prior.Build) + 1)}";
    }

    private void NewDraft()
    {
        var current = ReadCurrent();
        SetDraft(current is null ? new(1, "collection", "New collection", "1.0.0", "",
            "fabric", [], "1.0.0", "", DateTimeOffset.UtcNow, [], []) :
            current with { ReleaseVersion = NextVersion(current), ReleasedAt = DateTimeOffset.UtcNow, ReleaseNotes = "" });
    }

    private void OpenDraft()
    {
        var dialog = new OpenFileDialog { Filter = "Manifest JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) == true)
            draft.Text = ReadText(dialog.FileName);
    }

    private void SaveDraft()
    {
        var dialog = new SaveFileDialog { Filter = "Manifest JSON (*.json)|*.json", FileName = "release.draft.json" };
        if (dialog.ShowDialog(this) == true)
            LocalFiles.WriteAtomically(dialog.FileName, System.Text.Encoding.UTF8.GetBytes(draft.Text));
    }

    private void CreateKey()
    {
        var dialog = new SaveFileDialog { Filter = "Private development key (*.pem)|*.pem", FileName = "development-private.pem", OverwritePrompt = false };
        if (dialog.ShowDialog(this) != true)
            return;
        ReleaseWorkspace.CreateDevelopmentKey(dialog.FileName);
        Succeed("Development key generated. Store the private PEM securely.");
    }

    private void Compare()
    {
        var candidate = Parse();
        candidate.Validate();
        Succeed(DescribeChanges(ReadCurrent(), candidate));
    }

    private void Approve()
    {
        var candidate = Parse();
        candidate.Validate();
        var changes = DescribeChanges(ReadCurrent(), candidate);
        var dialog = new OpenFileDialog { Filter = "Private development key (*.pem)|*.pem" };
        if (dialog.ShowDialog(this) != true || MessageBox.Show(this,
            $"Approve and sign {candidate.DisplayName} {candidate.ReleaseVersion}?\n\n{changes}", "Approve release",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        ReleaseWorkspace.Approve(candidate, ReadText(dialog.FileName));
        Succeed($"Approved {candidate.ReleaseVersion}. The player can load it from {ReleaseWorkspace.Current}.");
    }

    private void OpenHistory()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Signed manifest (*.json)|*.json",
            InitialDirectory = ReleaseWorkspace.DirectoryPath
        };
        if (dialog.ShowDialog(this) != true)
            return;
        var old = ManifestSigning.Verify(System.Text.Encoding.UTF8.GetBytes(ReadText(dialog.FileName)), ReadPublicKey());
        SetDraft(old with { ReleaseVersion = NextVersion(ReadCurrent()), ReleasedAt = DateTimeOffset.UtcNow,
            ReleaseNotes = $"Restore release {old.ReleaseVersion}." });
    }

    private async Task ScanAsync()
    {
        var dialog = new OpenFolderDialog { Title = "Select the server's mods directory" };
        if (dialog.ShowDialog(this) != true)
            return;
        var directory = SafePaths.LocalPath(dialog.FolderName);
        var excluded = exclusions.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        var current = ReadCurrent()?.Mods.ToDictionary(mod => mod.Id) ?? [];
        report.Text = await Task.Run(() =>
        {
            var lines = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(directory, "*.jar"))
            {
                try
                {
                    var metadata = JarMetadata.Read(path);
                    if (metadata is null)
                    {
                        lines.Add($"Unknown: {Path.GetFileName(path)}");
                        continue;
                    }
                    var state = !seen.Add(metadata.Id) ? "Duplicate ID" :
                        excluded.Contains(metadata.Id) ? "Excluded" :
                        metadata.Environment == "server" ? "Server only" :
                        !current.TryGetValue(metadata.Id, out var approved) ? "New or unknown — review" :
                        approved.Version != metadata.Version ? "Changed version — review" : "Same version";
                    lines.Add($"{state}  |  {metadata.Id}  {metadata.Version}  |  {metadata.Environment}");
                    if (metadata.Dependencies.Count > 0)
                        lines.Add("  " + string.Join(", ", metadata.Dependencies.Select(pair => $"{pair.Key} {pair.Value}")));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    lines.Add($"Unreadable: {Path.GetFileName(path)} ({exception.GetType().Name})");
                }
            }
            lines.AddRange(current.Keys.Where(id => !seen.Contains(id)).Select(id => $"Absent from server: {id}"));
            return string.Join(Environment.NewLine, lines);
        });
        Succeed("Server metadata scanned. Review the Catalog and server review tab.");
    }

    private async Task FindVersionsAsync()
    {
        catalogFiles.ItemsSource = null;
        var candidate = Parse();
        var catalog = new ModrinthCatalog();
        using var versions = await catalog.VersionsAsync(project.Text.Trim(), candidate.MinecraftVersion, CancellationToken.None);
        var lines = new List<string>();
        var options = new List<CatalogFile>();
        foreach (var version in versions.RootElement.EnumerateArray())
        {
            lines.Add($"Version {version.GetProperty("version_number").GetString()}");
            foreach (var file in version.GetProperty("files").EnumerateArray())
            {
                lines.Add($"  {file.GetProperty("filename").GetString()}  |  {file.GetProperty("size").GetInt64()} bytes");
                lines.Add($"  {file.GetProperty("url").GetString()}");
                lines.Add($"  SHA-512 {file.GetProperty("hashes").GetProperty("sha512").GetString()}");
                var filename = file.GetProperty("filename").GetString()!;
                if (ReleaseManifest.SafeJarName(filename))
                    options.Add(new($"{version.GetProperty("version_number").GetString()} · {filename}",
                        filename, new Uri(file.GetProperty("url").GetString()!), file.GetProperty("size").GetInt64(),
                        file.GetProperty("hashes").GetProperty("sha512").GetString()!, candidate.MinecraftVersion));
            }
            foreach (var dependency in version.GetProperty("dependencies").EnumerateArray())
                lines.Add("  Provider dependency: " + dependency.GetRawText());
        }
        report.Text = lines.Count == 0 ? "No compatible versions returned." : string.Join(Environment.NewLine, lines);
        catalogFiles.ItemsSource = options;
        Succeed("Select an exact catalog file to verify and import into the draft.");
    }

    private sealed record CatalogFile(string Label, string Filename, Uri Url, long Size, string Sha512, string Minecraft);

    private async Task ImportAsync()
    {
        if (catalogFiles.SelectedItem is not CatalogFile file)
            throw new InvalidOperationException("Select an exact catalog file first.");
        var candidate = Parse();
        if (file.Minecraft != candidate.MinecraftVersion || candidate.Loader != "fabric")
            throw new InvalidOperationException("Search again for the draft's current Minecraft and loader requirements.");
        var path = SafePaths.LocalPath(Path.Combine(LocalFiles.DataDirectory, Guid.NewGuid().ToString("N") + ".tmp"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var download = new ModFile("pending", "pending", file.Filename, file.Url, file.Size, file.Sha512, []);
            await VerifiedDownload.FetchAsync(download, path, new Progress<string>(message => status.Text = message), default);
            var metadata = JarMetadata.Read(path) ?? throw new InvalidDataException("The file has no Fabric metadata.");
            if (metadata.Environment is not ("*" or "client") ||
                exclusions.Text.Split(',', StringSplitOptions.TrimEntries).Contains(metadata.Id, StringComparer.Ordinal))
                throw new InvalidDataException("The file is excluded or its client compatibility requires review.");
            if (Parse().MinecraftVersion != file.Minecraft || Parse().Loader != "fabric")
                throw new InvalidOperationException("The draft requirements changed during import.");

            candidate = Parse();
            var dependencies = metadata.Dependencies.Keys.Where(id => id is not ("minecraft" or "fabricloader" or "java")
                && candidate.Mods.Any(mod => mod.Id == id)).ToArray();
            var imported = download with { Id = metadata.Id, Version = metadata.Version, Dependencies = dependencies };
            SetDraft(candidate with
            {
                Mods = [.. candidate.Mods.Where(mod => mod.Id != imported.Id), imported],
                ObsoleteMods = candidate.ObsoleteMods.Where(id => id != imported.Id).ToArray()
            });
            report.Text = $"Verified {imported.Id} {imported.Version}\n\n" +
                string.Join("\n", metadata.Dependencies.Select(pair => $"{pair.Key} {pair.Value}"));
            Succeed("Imported the verified file. Review listed dependencies and version constraints before approval.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string ReadText(string path)
    {
        path = SafePaths.LocalPath(path);
        if (new FileInfo(path).Length > ManifestSigning.MaximumEnvelopeSize)
            throw new InvalidDataException("The selected file exceeds the size limit.");
        return File.ReadAllText(path);
    }

    private static string DescribeChanges(ReleaseManifest? current, ReleaseManifest draft)
    {
        var before = current?.Mods.ToDictionary(mod => mod.Id) ?? [];
        var after = draft.Mods.ToDictionary(mod => mod.Id);
        var added = after.Keys.Except(before.Keys).Select(id => "+ " + id);
        var removed = before.Keys.Except(after.Keys).Select(id => "- " + id);
        var changed = after.Keys.Intersect(before.Keys).Where(id => before[id].Sha512 != after[id].Sha512)
            .Select(id => $"~ {id}  {before[id].Version} to {after[id].Version}");
        var changes = added.Concat(removed).Concat(changed).ToArray();
        return changes.Length == 0 ? "Draft validated. No mod file changes." : string.Join("\n", changes);
    }

    private void Succeed(string message)
    {
        status.Foreground = DesktopStyle.Brush("#7DE1A4");
        status.Text = message;
    }
}
