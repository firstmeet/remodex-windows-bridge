using Xunit;

namespace RemodexWindows.Tests;

public sealed class WindowsXamlStructureTests
{
    private static readonly string Root = FindRepoRoot();

    [Fact]
    public void ThreadsPageDisablesWatchUntilAThreadIsSelectedAndShowsEmptyState()
    {
        var xaml = Read("RemodexWindows", "Pages", "ThreadsPage.xaml");

        Assert.Contains("IsEnabled=\"{Binding CanWatchSelectedThread}\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"OpenSelectedThreadButton\"", xaml);
        Assert.Contains("ThreadsEmptyVisibility", xaml);
        Assert.DoesNotContain("ColumnDefinition Width=\"220\"", xaml);
    }

    [Fact]
    public void DiagnosticsPageCanOpenAndCopySelectedDiagnostic()
    {
        var xaml = Read("RemodexWindows", "Pages", "DiagnosticsPage.xaml");
        var code = Read("RemodexWindows", "Pages", "DiagnosticsPage.xaml.cs");

        Assert.Contains("OpenDiagnostic_Click", xaml);
        Assert.Contains("CopyDiagnostic_Click", xaml);
        Assert.Contains("CopyDiagnosticBundle_Click", xaml);
        Assert.Contains("SelectedDiagnosticDetail", xaml);
        Assert.Contains("OpenDiagnostic(ViewModel.SelectedDiagnostic)", code);
        Assert.Contains("BuildDiagnosticBundle", code);
        Assert.Contains("RunDiagnosticsAsync", code);
    }

    [Fact]
    public void PairingPageShowsSafeTrustedDeviceSummary()
    {
        var xaml = Read("RemodexWindows", "Pages", "PairingPage.xaml");

        Assert.Contains("Trusted devices", xaml);
        Assert.Contains("TrustedDevices.State", xaml);
        Assert.Contains("TrustedDevices.DeviceLabels", xaml);
        Assert.Contains("TrustedDevices.Detail", xaml);
        Assert.DoesNotContain("IdentityPublicKey", xaml);
        Assert.DoesNotContain("IdentityPrivateKey", xaml);
        Assert.DoesNotContain("sessionId", xaml);
    }

    [Fact]
    public void ConnectionPageShowsNativeWindowsVersion()
    {
        var xaml = Read("RemodexWindows", "Pages", "ConnectionPage.xaml");

        Assert.Contains("Version", xaml);
        Assert.Contains("Status.CurrentVersion", xaml);
    }

    [Fact]
    public void RuntimePageShowsCodexRuntimeSummaryAndAdapts()
    {
        var xaml = Read("RemodexWindows", "Pages", "CodexRuntimePage.xaml");

        Assert.Contains("Codex app-server", xaml);
        Assert.Contains("CodexRuntime.State", xaml);
        Assert.Contains("CodexRuntime.Source", xaml);
        Assert.Contains("CodexRuntime.Detail", xaml);
        Assert.Contains("CodexRuntime.ActionHint", xaml);
        Assert.Contains("RuntimeHintCard.(Grid.Row)", xaml);
    }

    [Fact]
    public void SettingsIconButtonsHaveAccessibleNamesAndValidation()
    {
        var xaml = Read("RemodexWindows", "Pages", "SettingsPage.xaml");

        Assert.Contains("SettingsValidationMessage", xaml);
        Assert.Contains("AutomationProperties.Name=\"Choose repository root\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Open sessions directory\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Relay URL\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Push service URL\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"TestRelayButton\"", xaml);
        Assert.Contains("RelayProbeMessage", xaml);
        Assert.Contains("AutomationProperties.Name=\"Codex app-server endpoint\"", xaml);
        Assert.Contains("Open bridge when Remodex starts", xaml);
        Assert.Contains("Keep Windows awake while bridge is running", xaml);
        Assert.Contains("Automatically refresh local status", xaml);
        Assert.Contains("Refresh interval", xaml);
        Assert.Contains("Minimum=\"5\"", xaml);
        Assert.Contains("Maximum=\"300\"", xaml);
        Assert.Contains("Node.js and phodex-bridge scripts are not required", xaml);
        Assert.Contains("x:Name=\"RepoRootTextBox\"", xaml);
        Assert.Contains("x:Name=\"PickRepoRootButton\"", xaml);
        Assert.Contains("x:Name=\"StateDirectoryTextBox\"", xaml);
        Assert.Contains("x:Name=\"OpenStateDirectoryButton\"", xaml);
        Assert.Contains("Setter Target=\"RepoRootTextBox.(Grid.ColumnSpan)\" Value=\"2\"", xaml);
        Assert.Contains("Setter Target=\"StateDirectoryTextBox.(Grid.ColumnSpan)\" Value=\"3\"", xaml);
        Assert.Contains("Setter Target=\"SessionsDirectoryTextBox.(Grid.ColumnSpan)\" Value=\"3\"", xaml);
        Assert.Contains("Setter Target=\"OpenSessionsDirectoryButton.(Grid.Row)\" Value=\"1\"", xaml);
        Assert.DoesNotContain("Bridge script", xaml);
        Assert.DoesNotContain("<AutomationProperties.Name>", xaml);
    }

    [Fact]
    public void MainWindowShowsBusyProgress()
    {
        var xaml = Read("RemodexWindows", "MainWindow.xaml");
        var code = Read("RemodexWindows", "MainWindow.xaml.cs");

        Assert.Contains("BusyVisibility", xaml);
        Assert.Contains("IsIndeterminate=\"True\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"NavPairing\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"NavSettings\"", xaml);
        Assert.Contains("ViewModel.InitializeAsync()", code);
        Assert.Contains("DispatcherTimer", code);
        Assert.Contains("RefreshSettingsChanged", code);
        Assert.Contains("AutoRefreshTimer_Tick", code);
    }

    [Fact]
    public void WindowsCompanionDoesNotCompileNodeBridgeRuntime()
    {
        Assert.False(File.Exists(Path.Combine(Root, "RemodexWindows", "Services", "CliBridgeControlService.cs")));
        Assert.False(File.Exists(Path.Combine(Root, "RemodexWindows", "Services", "NodeBridgeCommandRunner.cs")));

        var project = Read("RemodexWindows", "RemodexWindows.csproj");
        Assert.DoesNotContain("CliBridgeControlService", project);
        Assert.DoesNotContain("NodeBridgeCommandRunner", project);
    }

    [Fact]
    public void PagesExposeAutomationRootsForUiAutomationTests()
    {
        Assert.Contains("DashboardPageRoot", Read("RemodexWindows", "Pages", "DashboardPage.xaml"));
        Assert.Contains("PairingPageRoot", Read("RemodexWindows", "Pages", "PairingPage.xaml"));
        Assert.Contains("ConnectionPageRoot", Read("RemodexWindows", "Pages", "ConnectionPage.xaml"));
        Assert.Contains("ThreadsPageRoot", Read("RemodexWindows", "Pages", "ThreadsPage.xaml"));
        Assert.Contains("DiagnosticsPageRoot", Read("RemodexWindows", "Pages", "DiagnosticsPage.xaml"));
        Assert.Contains("SettingsPageRoot", Read("RemodexWindows", "Pages", "SettingsPage.xaml"));
    }

    private static string Read(params string[] parts)
    {
        return File.ReadAllText(Path.Combine([Root, .. parts]));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "RemodexWindows")) &&
                Directory.Exists(Path.Combine(directory.FullName, "RemodexWindows.Tests")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
