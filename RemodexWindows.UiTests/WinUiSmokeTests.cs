using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RemodexWindows.UiTests;

public sealed class WinUiSmokeTests : IClassFixture<WinUiSmokeTests.AppFixture>
{
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpShowWindow = 0x0040;
    private readonly UIA3Automation _automation;
    private readonly Application _application;
    private readonly Window _window;
    private readonly ConditionFactory _conditions;

    public WinUiSmokeTests(AppFixture fixture)
    {
        _automation = fixture.Automation;
        _application = fixture.Application;
        _window = fixture.Window;
        _conditions = fixture.Conditions;
    }

    [Fact]
    public void ShellStartsWithDashboardAndPrimaryNavigation()
    {
        SetWindowSize(1100, 820);
        SelectNavigationItem("Dashboard");
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(1));

        Assert.Equal("Remodex", _window.Title);
        Assert.NotNull(FindByName("Dashboard"));
        Assert.NotNull(FindByName("Pairing"));
        Assert.NotNull(FindByName("Settings"));
        Assert.NotNull(FindByName("Recent Threads"));
    }

    [Theory]
    [InlineData("Pairing", "Trusted devices")]
    [InlineData("Connection", "Start bridge")]
    [InlineData("Threads", "Open selected")]
    [InlineData("Diagnostics", "Open")]
    [InlineData("Settings", "Save")]
    public void NavigationPagesExposeExpectedAutomationElements(
        string navigationName,
        string commandName)
    {
        SetWindowSize(1100, 820);
        SelectNavigationItem(navigationName);
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));

        Assert.NotNull(WaitForName(commandName, TimeSpan.FromSeconds(5)));
        if (navigationName == "Settings")
        {
            Assert.NotNull(WaitForName("Relay URL", TimeSpan.FromSeconds(5)));
            Assert.NotNull(WaitForName("Push service URL", TimeSpan.FromSeconds(5)));
            Assert.NotNull(WaitForName("Test relay", TimeSpan.FromSeconds(5)));
            Assert.NotNull(WaitForName("Automatically refresh local status", TimeSpan.FromSeconds(5)));
            Assert.NotNull(WaitForName("Refresh interval", TimeSpan.FromSeconds(5)));
        }

        if (navigationName == "Diagnostics")
        {
            Assert.NotNull(WaitForName("Copy bundle", TimeSpan.FromSeconds(5)));
        }
    }

    [Theory]
    [InlineData("wide", 1280, 860, "Dashboard", "Recent Threads")]
    [InlineData("medium", 900, 760, "Pairing", "Refresh QR")]
    [InlineData("narrow", 520, 760, "Settings", "Save")]
    public void RepresentativePagesRenderAtWindowSizes(
        string sizeName,
        int width,
        int height,
        string navigationName,
        string expectedElementName)
    {
        SetWindowSize(1100, height);
        SelectNavigationItem(navigationName);
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));
        SetWindowSize(width, height);

        Assert.NotNull(WaitForName(expectedElementName, TimeSpan.FromSeconds(5)));
        if (navigationName == "Settings")
        {
            Assert.NotNull(WaitForName("Open sessions directory", TimeSpan.FromSeconds(5)));
            Assert.NotNull(WaitForName("Choose state directory", TimeSpan.FromSeconds(5)));
        }

        var bounds = _window.BoundingRectangle;
        Assert.True(bounds.Width >= width - 80, $"Expected width near {width}, got {bounds.Width}.");
        Assert.True(bounds.Height >= height - 80, $"Expected height near {height}, got {bounds.Height}.");

        var screenshot = Path.Combine(ArtifactDirectory(), $"{sizeName}-{navigationName}.png");
        CaptureWindowToFile(screenshot);
        AssertScreenshotLooksReal(screenshot);
    }

    [Theory]
    [InlineData("Dashboard", "Recent Threads")]
    [InlineData("Pairing", "Refresh QR")]
    [InlineData("Connection", "Start bridge")]
    [InlineData("Codex Runtime", "Codex app-server")]
    [InlineData("Threads", "Open selected")]
    [InlineData("Diagnostics", "Run checks")]
    [InlineData("Settings", "Save")]
    public void EveryPrimaryPageRendersAtMediumSize(string navigationName, string expectedElementName)
    {
        SetWindowSize(960, 760);
        SelectNavigationItem(navigationName);
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));

        Assert.NotNull(WaitForName(expectedElementName, TimeSpan.FromSeconds(5)));
        var screenshot = Path.Combine(ArtifactDirectory(), $"page-{SafeName(navigationName)}.png");
        CaptureWindowToFile(screenshot);
        AssertScreenshotLooksReal(screenshot);
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void DashboardRendersInConfiguredTheme(string theme)
    {
        SetWindowSize(1100, 820);
        ApplyTheme(theme);
        SelectNavigationItem("Dashboard");
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));

        Assert.NotNull(WaitForName("Recent Threads", TimeSpan.FromSeconds(5)));
        var screenshot = Path.Combine(ArtifactDirectory(), $"theme-{theme}-Dashboard.png");
        CaptureWindowToFile(screenshot);
        AssertScreenshotLooksReal(screenshot);
    }

    [Fact]
    public void DarkThemeNavigationPaneIsNotWhite()
    {
        SetWindowSize(1100, 820);
        ApplyTheme("Dark");
        SelectNavigationItem("Dashboard");
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));

        var screenshot = Path.Combine(ArtifactDirectory(), "theme-Dark-navigation-pane.png");
        CaptureWindowToFile(screenshot);

        using var bitmap = new Bitmap(screenshot);
        var sampleRegion = NavigationPaneSampleRegion(bitmap);
        var average = AverageColor(bitmap, sampleRegion);

        Assert.False(
            IsNearlyWhite(average),
            $"Expected dark NavigationView pane pixels, but sampled near-white RGB({average.R},{average.G},{average.B}) from {sampleRegion} in {screenshot}.");
    }

    private AutomationElement? FindByAutomationId(string automationId)
    {
        return _window.FindFirstDescendant(_conditions.ByAutomationId(automationId));
    }

    private AutomationElement? FindByName(string name)
    {
        return _window.FindFirstDescendant(_conditions.ByName(name));
    }

    private AutomationElement WaitForName(string name, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var element = FindByName(name);
            if (element is not null)
            {
                return element;
            }

            Thread.Sleep(100);
        }

        throw new TimeoutException($"Timed out waiting for automation element named '{name}'.");
    }

    private AutomationElement WaitForElement(string automationId, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var element = FindByAutomationId(automationId);
            if (element is not null)
            {
                return element;
            }

            Thread.Sleep(100);
        }

        throw new TimeoutException($"Timed out waiting for automation element '{automationId}'.");
    }

    private void SetWindowSize(int width, int height)
    {
        _window.SetForeground();
        _window.Patterns.Window.Pattern.SetWindowVisualState(FlaUI.Core.Definitions.WindowVisualState.Normal);
        SetWindowPos(_window.Properties.NativeWindowHandle.Value, IntPtr.Zero, 40, 40, width, height, SwpNoZOrder | SwpShowWindow);
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));
    }

    private void ApplyTheme(string theme)
    {
        SelectNavigationItem("Settings");
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));
        var comboBox = WaitForName("App theme", TimeSpan.FromSeconds(5)).AsComboBox();
        comboBox.Expand();
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(1));
        InvokeOrClick(WaitForName(theme, TimeSpan.FromSeconds(5)));
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(1));
        InvokeOrClick(WaitForName("Save", TimeSpan.FromSeconds(5)));
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));
    }

    private static void InvokeOrClick(AutomationElement element)
    {
        if (element.Patterns.SelectionItem.IsSupported)
        {
            element.Patterns.SelectionItem.Pattern.Select();
            return;
        }

        if (element.Patterns.Invoke.IsSupported)
        {
            element.Patterns.Invoke.Pattern.Invoke();
            return;
        }

        element.Click();
    }

    private void CaptureWindowToFile(string path)
    {
        _window.SetForeground();
        Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(1));
        TryBringRemodexToForeground();
        _window.CaptureToFile(path);
    }

    private static void AssertScreenshotLooksReal(string screenshot)
    {
        var fileInfo = new FileInfo(screenshot);
        Assert.True(fileInfo.Exists, $"Expected screenshot {screenshot}.");
        Assert.True(fileInfo.Length > 1_000, $"Screenshot {screenshot} was unexpectedly small.");

        using var bitmap = new Bitmap(screenshot);
        Assert.True(bitmap.Width >= 400, $"Screenshot {screenshot} was unexpectedly narrow.");
        Assert.True(bitmap.Height >= 300, $"Screenshot {screenshot} was unexpectedly short.");
        Assert.True(HasVisibleContrast(bitmap), $"Screenshot {screenshot} was unexpectedly blank.");
    }

    private void SelectNavigationItem(string name)
    {
        var item = TryFindNavigationItem(name) ?? WaitForName(name, TimeSpan.FromSeconds(5));
        if (item.Patterns.SelectionItem.IsSupported)
        {
            item.Patterns.SelectionItem.Pattern.Select();
            return;
        }

        if (item.Patterns.Invoke.IsSupported)
        {
            item.Patterns.Invoke.Pattern.Invoke();
            return;
        }

        item.Focus();
        Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ENTER);
    }

    private AutomationElement? TryFindNavigationItem(string name)
    {
        var automationId = name switch
        {
            "Dashboard" => "NavDashboard",
            "Pairing" => "NavPairing",
            "Connection" => "NavConnection",
            "Codex Runtime" => "NavRuntime",
            "Threads" => "NavThreads",
            "Diagnostics" => "NavDiagnostics",
            "Settings" => "NavSettings",
            _ => null,
        };

        return automationId is null ? null : FindByAutomationId(automationId);
    }

    private void TryBringRemodexToForeground()
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var foregroundTitle = GetWindowTitle(GetForegroundWindow());
            if (string.Equals(foregroundTitle, "Remodex", StringComparison.Ordinal))
            {
                return;
            }

            _window.SetForeground();
            Thread.Sleep(100);
        }
    }

    private static Window WaitForMainWindow(Application application, UIA3Automation automation, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var window = application.GetMainWindow(automation);
            if (window is not null)
            {
                return window;
            }

            Thread.Sleep(100);
        }

        throw new TimeoutException("Timed out waiting for the Remodex window.");
    }

    private static Application LaunchWithIsolatedSettings(string exePath, string settingsPath, out int processId)
    {
        var startInfo = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
        };
        startInfo.Environment["REMODEX_WINDOWS_SETTINGS_PATH"] = settingsPath;

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start RemodexWindows.");

        processId = process.Id;
        return Application.Attach(process);
    }

    private static void WriteIsolatedSettings(string settingsPath)
    {
        var root = FindRepoRoot();
        var testRoot = Path.GetDirectoryName(settingsPath)!;
        var stateRoot = Path.Combine(testRoot, ".remodex");
        var sessionsRoot = Path.Combine(testRoot, "sessions");
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(sessionsRoot);
        var settings = new
        {
            RepoRoot = root,
            StateDirectory = stateRoot,
            SessionsDirectory = sessionsRoot,
            RelayUrl = "ws://127.0.0.1:9000/relay",
            PushServiceUrl = "http://127.0.0.1:9100/push",
            CodexEndpoint = "",
            Theme = "Default",
            StartBridgeInForeground = true,
            KeepAwakeEnabled = false,
            AutoRefreshEnabled = false,
            AutoRefreshIntervalSeconds = 15,
        };
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
    }

    private static string ResolveAppExePath()
    {
        var root = FindRepoRoot();
        var exePath = Path.Combine(
            root,
            "RemodexWindows",
            "bin",
            "x64",
            "Debug",
            "net9.0-windows10.0.19041.0",
            "win-x64",
            "RemodexWindows.exe");

        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException("Build RemodexWindows before running UI tests.", exePath);
        }

        return exePath;
    }

    private static string ArtifactDirectory()
    {
        var directory = Path.Combine(FindRepoRoot(), "RemodexWindows.UiTests", "artifacts");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string SafeName(string value)
    {
        return string.Concat(value.Select(static ch => char.IsLetterOrDigit(ch) ? ch : '-'));
    }

    private static Rectangle NavigationPaneSampleRegion(Bitmap bitmap)
    {
        var width = Math.Min(260, Math.Max(40, bitmap.Width / 4));
        var x = Math.Min(24, Math.Max(0, bitmap.Width - width));
        var y = Math.Min(96, Math.Max(0, bitmap.Height / 8));
        var height = Math.Min(Math.Max(80, bitmap.Height / 2), bitmap.Height - y - 24);

        return new Rectangle(x, y, width, Math.Max(1, height));
    }

    private static Color AverageColor(Bitmap bitmap, Rectangle region)
    {
        using var clone = bitmap.Clone(region, PixelFormat.Format32bppArgb);
        var data = clone.LockBits(
            new Rectangle(0, 0, clone.Width, clone.Height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

        try
        {
            long red = 0;
            long green = 0;
            long blue = 0;
            var count = 0;
            var stride = Math.Abs(data.Stride);
            var bytes = new byte[stride * clone.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);

            for (var y = 0; y < clone.Height; y += 8)
            {
                var row = y * stride;
                for (var x = 0; x < clone.Width; x += 8)
                {
                    var offset = row + x * 4;
                    blue += bytes[offset];
                    green += bytes[offset + 1];
                    red += bytes[offset + 2];
                    count++;
                }
            }

            return Color.FromArgb(
                (int)(red / count),
                (int)(green / count),
                (int)(blue / count));
        }
        finally
        {
            clone.UnlockBits(data);
        }
    }

    private static bool IsNearlyWhite(Color color)
    {
        return color.R >= 235 && color.G >= 235 && color.B >= 235;
    }

    private static bool HasVisibleContrast(Bitmap bitmap)
    {
        var min = 255;
        var max = 0;
        for (var y = 0; y < bitmap.Height; y += 20)
        {
            for (var x = 0; x < bitmap.Width; x += 20)
            {
                var color = bitmap.GetPixel(x, y);
                var luminance = (color.R + color.G + color.B) / 3;
                min = Math.Min(min, luminance);
                max = Math.Max(max, luminance);
                if (max - min > 20)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "RemodexWindows")) &&
                Directory.Exists(Path.Combine(directory.FullName, "RemodexWindows.UiTests")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static void StopExistingInstances()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("RemodexWindows"))
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch
            {
                // Best effort cleanup before the smoke test starts.
            }
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup for per-test isolated settings.
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    private static string GetWindowTitle(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(256);
        _ = GetWindowText(hWnd, builder, builder.Capacity);
        return builder.ToString();
    }

    public sealed class AppFixture : IDisposable
    {
        private readonly string _settingsDirectory;
        private readonly int _applicationProcessId;

        public AppFixture()
        {
            StopExistingInstances();
            _settingsDirectory = Path.Combine(Path.GetTempPath(), "remodex-windows-ui-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_settingsDirectory);
            var settingsPath = Path.Combine(_settingsDirectory, "settings.json");
            WriteIsolatedSettings(settingsPath);

            Automation = new UIA3Automation();
            Conditions = new ConditionFactory(new UIA3PropertyLibrary());
            Application = LaunchWithIsolatedSettings(ResolveAppExePath(), settingsPath, out _applicationProcessId);
            Window = WaitForMainWindow(Application, Automation, TimeSpan.FromSeconds(15));
            SetWindowPos(Window.Properties.NativeWindowHandle.Value, IntPtr.Zero, 40, 40, 1100, 820, SwpNoZOrder | SwpShowWindow);
            Wait.UntilInputIsProcessed(TimeSpan.FromSeconds(2));
        }

        public UIA3Automation Automation { get; }

        public Application Application { get; }

        public Window Window { get; }

        public ConditionFactory Conditions { get; }

        public void Dispose()
        {
            StopProcessTree(_applicationProcessId);
            StopExistingInstances();
            TryDeleteDirectory(_settingsDirectory);
        }
    }

    private static void StopProcessTree(int processId)
    {
        try
        {
            var process = System.Diagnostics.Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch
        {
            // Best effort cleanup for the test-owned app instance.
        }
    }
}
