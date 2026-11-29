using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

namespace Modpack.Installer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new PlayerWindow(e.Args is ["--minecraft-root", var root] ? root : null);
        MainWindow.Show();
    }
}

internal sealed class PlayerWindow : Window
{
    private readonly MinecraftDiscoveryService discovery = new();
    private readonly ComboBox profiles = new() { DisplayMemberPath = "Name", Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock profileInfo = DesktopStyle.Label("");
    private readonly TextBlock releaseInfo = DesktopStyle.Label("");
    private readonly TextBlock status = DesktopStyle.Label("");
    private readonly ProgressBar progressBar = new() { Height = 5, Visibility = Visibility.Collapsed };
    private readonly Dictionary<ModAction, Button> actions = [];
    private readonly Button cancel;
    private readonly WrapPanel navigation = new();
    private CancellationTokenSource? active;
    private VerifiedRelease? available;
    private InstallationRecord? installed;
    private ReleaseManifest? installedManifest;
    private ManifestTrust? trust;
    private string root = MinecraftDiscoveryService.DefaultRoot;
    private string? preferredId;
    private static string ProfilePath => Path.Combine(LocalFiles.DataDirectory, "selected-profile.txt");

    internal PlayerWindow(string? initialRoot)
    {
        if (initialRoot is not null)
            root = initialRoot;
        DesktopStyle.Apply(this, "Modpack Installer", 740, 665);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(DesktopStyle.Header(this, "Modpack Installer"));
        var installation = new StackPanel();
        installation.Children.Add(DesktopStyle.Label("Minecraft installation", 17, true));
        installation.Children.Add(profiles);
        installation.Children.Add(profileInfo);
        installation.Children.Add(navigation);
        navigation.Children.Add(DesktopStyle.Button("Choose Minecraft folder", async (_, _) => await ChooseAsync(false)));
        navigation.Children.Add(DesktopStyle.Button("Search directory or drive", async (_, _) => await ChooseAsync(true)));
        navigation.Children.Add(DesktopStyle.Button("Refresh", async (_, _) => await RefreshAsync()));
        panel.Children.Add(DesktopStyle.Card(installation));
        var releases = new StackPanel();
        releases.Children.Add(DesktopStyle.Label("Managed collection", 17, true));
        releases.Children.Add(releaseInfo);
        panel.Children.Add(DesktopStyle.Card(releases));
        var controls = new UniformGrid { Columns = 2 };
        foreach (var action in Enum.GetValues<ModAction>())
        {
            var button = DesktopStyle.Button(action.ToString(), async (_, _) => await RunAsync(action));
            button.IsEnabled = false;
            actions.Add(action, button);
            controls.Children.Add(button);
        }
        panel.Children.Add(controls);
        panel.Children.Add(progressBar);
        panel.Children.Add(status);
        cancel = DesktopStyle.Button("Cancel", (_, _) => active?.Cancel());
        cancel.IsEnabled = false;
        panel.Children.Add(cancel);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };

        profiles.SelectionChanged += async (_, _) =>
        {
            if (active is null)
                await ExecuteAsync(InspectSelectedAsync);
        };
        Loaded += async (_, _) =>
        {
            try
            {
                if (initialRoot is null && File.Exists(ProfilePath))
                {
                    var saved = File.ReadAllLines(SafePaths.LocalPath(ProfilePath));
                    if (saved.Length == 2)
                    {
                        root = SafePaths.LocalPath(saved[0]);
                        preferredId = saved[1];
                    }
                }
            }
            catch (IOException) { }
            await RefreshAsync();
        };
        Closing += (_, args) =>
        {
            if (active is not null)
            {
                active.Cancel();
                args.Cancel = true;
                status.Text = "Waiting for the current operation to stop safely.";
            }
        };
    }

    private Task RefreshAsync() => ExecuteAsync(async token =>
    {
        var found = await Task.Run(() => discovery.DiscoverSelection(root, MinecraftDiscoveryService.DefaultRoot), token);
        await SetProfilesAsync(found, token);
    });

    private async Task ChooseAsync(bool extended)
    {
        var dialog = new OpenFolderDialog { Title = extended ? "Search a folder or drive for Minecraft" :
            "Select the launcher root, profile game folder, or mods folder" };
        if (!extended && Directory.Exists(MinecraftDiscoveryService.DefaultRoot))
        {
            dialog.InitialDirectory = MinecraftDiscoveryService.DefaultRoot;
            dialog.DefaultDirectory = MinecraftDiscoveryService.DefaultRoot;
        }
        if (dialog.ShowDialog(this) != true)
            return;
        if (extended)
            await ExecuteAsync(async token =>
            {
                var found = await Task.Run(() =>
                {
                    var selected = discovery.DiscoverSelection(dialog.FolderName, MinecraftDiscoveryService.DefaultRoot);
                    return selected.Count > 0 ? selected : discovery.Search(dialog.FolderName, token);
                }, token);
                await SetProfilesAsync(found, token);
            });
        else
        {
            root = dialog.FolderName;
            preferredId = null;
            await RefreshAsync();
        }
    }

    private async Task SetProfilesAsync(IReadOnlyList<MinecraftProfile> found, CancellationToken token)
    {
        available = null;
        trust = null;
        var source = new PlayerReleaseSource(ReleaseWorkspace.Current, ReleaseWorkspace.PublicKey);
        available = await source.LoadAsync(token);
        trust = source.Trust;

        profiles.ItemsSource = found;
        var compatible = found.Where(candidate => available is not null && candidate.Matches(available.Manifest)).ToArray();
        profiles.SelectedItem = compatible.FirstOrDefault(candidate => candidate.Id == preferredId) ??
            (compatible.Length == 1 ? compatible[0] : found.Count == 1 ? found[0] : null);
        await InspectSelectedAsync(token);
    }

    private async Task InspectSelectedAsync(CancellationToken token)
    {
        installed = null;
        installedManifest = null;
        releaseInfo.Text = available is null ? "No authenticated release is available."
            : $"Available release  {available.Manifest.ReleaseVersion}  ·  {available.Manifest.Mods.Length} mods";
        if (profiles.SelectedItem is not MinecraftProfile profile)
        {
            profileInfo.Text = profiles.Items.Count > 0 ? "Select a detected profile to continue."
                : "No launcher profile matches this folder. In Minecraft Launcher, check the Fabric installation's Game Directory and launch that profile once.";
            return;
        }

        bool compatible = available is not null && profile.Matches(available.Manifest);
        profileInfo.Text = $"Minecraft {profile.MinecraftVersion}  ·  {profile.Loader} {profile.LoaderVersion}\n{profile.ModsDirectory}\n" +
            (compatible ? "Compatible with the available release." :
                available is null ? "Compatibility requires an authenticated release." :
                $"Requires Minecraft {available.Manifest.MinecraftVersion} and Fabric {string.Join(", ", available.Manifest.LoaderVersions)}.");
        if (trust is null)
            return;

        var manager = new ModManager(profile, LocalFiles.DataDirectory, trust);
        var details = await Task.Run(() =>
        {
            manager.Recover();
            var record = manager.ReadRecord();
            if (record is null)
                return (Record: record, Manifest: (ReleaseManifest?)null, Correct: 0);
            var manifest = trust.Verify(record.SignedManifest);
            var correct = record.Mods.Count(item => ReleaseManifest.SafeJarName(item.ActualFilename) &&
                VerifiedDownload.Matches(Path.Combine(profile.ModsDirectory, item.ActualFilename), item.Mod.Size, item.Mod.Sha512));
            return (Record: record, Manifest: (ReleaseManifest?)manifest, Correct: correct);
        }, token);
        installed = details.Record;
        installedManifest = details.Manifest;
        releaseInfo.Text += installed is null ? "\nNo collection installed." :
            $"\nInstalled  {installedManifest!.ReleaseVersion}  ·  {details.Correct}/{installed.Mods.Length} verified  ·  {installed.Mods.Length - details.Correct} need attention";
    }

    private async Task RunAsync(ModAction action)
    {
        if (profiles.SelectedItem is not MinecraftProfile profile || trust is null)
            return;
        await ExecuteAsync(async token =>
        {
            var reporter = new Progress<string>(message => status.Text = message);
            var manager = new ModManager(profile, LocalFiles.DataDirectory, trust);
            var warnings = await Task.Run(() => manager.RunAsync(action, available, preview => Dispatcher.Invoke(() =>
            {
                if (token.IsCancellationRequested ||
                    MessageBox.Show(this, preview, "Confirm " + action, MessageBoxButton.YesNo,
                        action == ModAction.Uninstall ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return false;
                var selection = profile.DirectSelection ? profile.GameDirectory : profile.Root;
                LocalFiles.WriteAtomically(ProfilePath, System.Text.Encoding.UTF8.GetBytes(selection + "\n" + profile.Id));
                return true;
            }), reporter, token), token);
            await InspectSelectedAsync(token);
            status.Foreground = DesktopStyle.Brush(warnings.Length > 0 ? "#F9C978" : "#7DE1A4");
            status.Text = warnings.Length > 0 ? string.Join("\n", warnings) : $"{action} completed.";
        });
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> work)
    {
        using var cancellation = new CancellationTokenSource();
        active = cancellation;
        profiles.IsEnabled = navigation.IsEnabled = false;
        cancel.IsEnabled = true;
        foreach (var button in actions.Values)
            button.IsEnabled = false;
        progressBar.Visibility = Visibility.Visible;
        progressBar.IsIndeterminate = true;
        status.Foreground = DesktopStyle.Muted;
        status.Text = "";
        bool success = false;
        try
        {
            await work(cancellation.Token);
            success = true;
        }
        catch (OperationCanceledException) { status.Text = "Cancelled."; }
        catch (Exception exception)
        {
            status.Foreground = DesktopStyle.Brush("#FFA0A0");
            status.Text = exception.Message;
            try
            {
                var log = SafePaths.LocalPath(Path.Combine(LocalFiles.DataDirectory, "diagnostics.log"));
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.AppendAllText(log, $"{DateTimeOffset.UtcNow:O} Player operation failed: {exception.GetType().Name}\n");
                status.Text += "\nDiagnostics: " + log;
            }
            catch (Exception loggingError) when (loggingError is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            active = null;
            profiles.IsEnabled = navigation.IsEnabled = true;
            cancel.IsEnabled = false;
            progressBar.Visibility = Visibility.Collapsed;
            if ((success || cancellation.IsCancellationRequested) && profiles.SelectedItem is MinecraftProfile profile)
            {
                bool compatible = available is not null && profile.Matches(available.Manifest);
                actions[ModAction.Install].IsEnabled = compatible && installed is null;
                actions[ModAction.Update].IsEnabled = compatible && installedManifest is not null &&
                    available!.Manifest.CollectionId == installedManifest.CollectionId &&
                    Version.Parse(available.Manifest.ReleaseVersion) > Version.Parse(installedManifest.ReleaseVersion);
                actions[ModAction.Repair].IsEnabled = installedManifest is not null && profile.Matches(installedManifest);
                actions[ModAction.Uninstall].IsEnabled = installed is not null;
            }
        }
    }
}
