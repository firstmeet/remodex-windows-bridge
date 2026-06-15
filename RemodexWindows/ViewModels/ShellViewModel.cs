using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using RemodexWindows.Models;
using RemodexWindows.Services;
using Windows.Storage.Streams;

namespace RemodexWindows.ViewModels;

public sealed class ShellViewModel : ObservableObject
{
    private readonly IBridgeControlService _bridgeControlService;
    private readonly ILocalSystemService _localSystemService;
    private readonly AppSettingsValidator _settingsValidator;
    private BridgeStatus _status = new("unknown", "unknown", "unknown", "", false, false, "", null);
    private AppSettings _settings;
    private PairingDisplay _pairing = PairingDisplay.Empty;
    private TrustedDeviceSummary _trustedDevices = TrustedDeviceSummary.Empty;
    private CodexRuntimeSummary _codexRuntime = new("Unknown", "Not checked", "Refresh status to inspect the Codex runtime.", "");
    private BitmapImage? _pairingQrImage;
    private ThreadSummary? _selectedThread;
    private DiagnosticEntry? _selectedDiagnostic;
    private bool _isBusy;
    private string _lastCommandMessage = "Ready.";
    private string _settingsValidationMessage = "";
    private string _relayProbeMessage = "Relay has not been tested yet.";

    public ShellViewModel(
        IBridgeControlService bridgeControlService,
        ILocalSystemService? localSystemService = null,
        AppSettingsValidator? settingsValidator = null)
    {
        _bridgeControlService = bridgeControlService;
        _localSystemService = localSystemService ?? new LocalSystemService();
        _settingsValidator = settingsValidator ?? new AppSettingsValidator();
        _settings = bridgeControlService.LoadSettings();
        _pairing = bridgeControlService.ReadPairingDisplay();
        _trustedDevices = bridgeControlService.ReadTrustedDeviceSummary();
        _codexRuntime = bridgeControlService.ReadCodexRuntimeSummary(_settings);
        ValidateSettings();
    }

    public BridgeStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusSummary));
                OnPropertyChanged(nameof(ConnectionBadge));
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanRunCommand));
                OnPropertyChanged(nameof(CanWatchSelectedThread));
                OnPropertyChanged(nameof(CanCopyPairingPayload));
                OnPropertyChanged(nameof(BusyVisibility));
            }
        }
    }

    public string LastCommandMessage
    {
        get => _lastCommandMessage;
        private set => SetProperty(ref _lastCommandMessage, value);
    }

    public string SettingsValidationMessage
    {
        get => _settingsValidationMessage;
        private set => SetProperty(ref _settingsValidationMessage, value);
    }

    public string RelayProbeMessage
    {
        get => _relayProbeMessage;
        private set => SetProperty(ref _relayProbeMessage, value);
    }

    public AppSettings Settings
    {
        get => _settings;
        private set
        {
            if (SetProperty(ref _settings, value))
            {
                OnPropertyChanged(nameof(RepoRoot));
                OnPropertyChanged(nameof(StateDirectory));
                OnPropertyChanged(nameof(SessionsDirectory));
                OnPropertyChanged(nameof(RelayUrl));
                OnPropertyChanged(nameof(PushServiceUrl));
                OnPropertyChanged(nameof(CodexEndpoint));
                OnPropertyChanged(nameof(SelectedThemeIndex));
                OnPropertyChanged(nameof(StartBridgeInForeground));
                OnPropertyChanged(nameof(KeepAwakeEnabled));
                OnPropertyChanged(nameof(AutoRefreshEnabled));
                OnPropertyChanged(nameof(AutoRefreshIntervalSeconds));
                ValidateSettings();
            }
        }
    }

    public PairingDisplay Pairing
    {
        get => _pairing;
        private set
        {
            if (SetProperty(ref _pairing, value))
            {
                OnPropertyChanged(nameof(PairingExpiresSummary));
                OnPropertyChanged(nameof(CanCopyPairingPayload));
            }
        }
    }

    public TrustedDeviceSummary TrustedDevices
    {
        get => _trustedDevices;
        private set => SetProperty(ref _trustedDevices, value);
    }

    public CodexRuntimeSummary CodexRuntime
    {
        get => _codexRuntime;
        private set => SetProperty(ref _codexRuntime, value);
    }

    public BitmapImage? PairingQrImage
    {
        get => _pairingQrImage;
        private set => SetProperty(ref _pairingQrImage, value);
    }

    public ThreadSummary? SelectedThread
    {
        get => _selectedThread;
        set
        {
            if (SetProperty(ref _selectedThread, value))
            {
                OnPropertyChanged(nameof(HasSelectedThread));
                OnPropertyChanged(nameof(CanWatchSelectedThread));
            }
        }
    }

    public DiagnosticEntry? SelectedDiagnostic
    {
        get => _selectedDiagnostic;
        set
        {
            if (SetProperty(ref _selectedDiagnostic, value))
            {
                OnPropertyChanged(nameof(SelectedDiagnosticDetail));
            }
        }
    }

    public string StatusSummary => $"Bridge {Status.ConnectionStatus} / Pairing {Status.PairingState} / Runtime {Status.CodexRuntimeState}";

    public string ConnectionBadge => Status.ConnectionStatus.Equals("connected", StringComparison.OrdinalIgnoreCase)
        ? "Connected"
        : "Disconnected";

    public bool HasError => !string.IsNullOrWhiteSpace(Status.LastError);

    public bool HasSelectedThread => SelectedThread is not null;

    public bool CanRunCommand => !IsBusy;

    public bool CanWatchSelectedThread => !IsBusy && HasSelectedThread;

    public bool CanCopyPairingPayload => !IsBusy && !string.IsNullOrWhiteSpace(Pairing.QrPayload);

    public Microsoft.UI.Xaml.Visibility BusyVisibility => IsBusy
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility ThreadsEmptyVisibility => Threads.Count == 0
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility DiagnosticsEmptyVisibility => Diagnostics.Count == 0
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public string PairingExpiresSummary => Pairing.ExpiresAt is null
        ? "No expiration published yet."
        : $"Expires {Pairing.ExpiresAt.Value.LocalDateTime:g}";

    public string RepoRoot
    {
        get => Settings.RepoRoot;
        set => Settings = Settings with { RepoRoot = value ?? "" };
    }

    public string StateDirectory
    {
        get => Settings.StateDirectory;
        set => Settings = Settings with { StateDirectory = value ?? "" };
    }

    public string SessionsDirectory
    {
        get => Settings.SessionsDirectory;
        set => Settings = Settings with { SessionsDirectory = value ?? "" };
    }

    public string RelayUrl
    {
        get => Settings.RelayUrl;
        set => Settings = Settings with { RelayUrl = value ?? "" };
    }

    public string PushServiceUrl
    {
        get => Settings.PushServiceUrl;
        set => Settings = Settings with { PushServiceUrl = value ?? "" };
    }

    public string CodexEndpoint
    {
        get => Settings.CodexEndpoint;
        set => Settings = Settings with { CodexEndpoint = value ?? "" };
    }

    public int SelectedThemeIndex
    {
        get => Settings.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0,
        };
        set => Settings = Settings with
        {
            Theme = value switch
            {
                1 => "Light",
                2 => "Dark",
                _ => "Default",
            },
        };
    }

    public bool StartBridgeInForeground
    {
        get => Settings.StartBridgeInForeground;
        set => Settings = Settings with { StartBridgeInForeground = value };
    }

    public bool KeepAwakeEnabled
    {
        get => Settings.KeepAwakeEnabled;
        set => Settings = Settings with { KeepAwakeEnabled = value };
    }

    public bool AutoRefreshEnabled
    {
        get => Settings.AutoRefreshEnabled;
        set => Settings = Settings with { AutoRefreshEnabled = value };
    }

    public int AutoRefreshIntervalSeconds
    {
        get => Settings.AutoRefreshIntervalSeconds;
        set => Settings = Settings with
        {
            AutoRefreshIntervalSeconds = Math.Clamp(
                value,
                AppSettings.MinAutoRefreshIntervalSeconds,
                AppSettings.MaxAutoRefreshIntervalSeconds),
        };
    }

    public ObservableCollection<ThreadSummary> Threads { get; } = [];

    public ObservableCollection<DiagnosticEntry> Diagnostics { get; } = [];

    public Action<string>? ThemeChanged { get; set; }

    public Action<AppSettings>? RefreshSettingsChanged { get; set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Settings.StartBridgeInForeground)
        {
            await StartBridgeAsync(cancellationToken);
            return;
        }

        await RefreshAsync(cancellationToken);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await RunBusyAsync(async () =>
        {
            Status = await _bridgeControlService.GetStatusAsync(cancellationToken);
            await ReplaceAsync(Threads, await _bridgeControlService.GetRecentThreadsAsync(cancellationToken));
            await ReplaceAsync(Diagnostics, await _bridgeControlService.GetDiagnosticsAsync(cancellationToken));
            NotifyCollectionStateChanged();
            await RefreshLocalSummariesAsync();
            LastCommandMessage = Status.LastUpdatedAt is null
                ? "Status refreshed."
                : $"Status refreshed at {Status.LastUpdatedAt.Value.LocalDateTime:t}.";
        });
    }

    public async Task RunDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        await RunBusyAsync(async () =>
        {
            Status = await _bridgeControlService.GetStatusAsync(cancellationToken);
            await ReplaceAsync(Threads, await _bridgeControlService.GetRecentThreadsAsync(cancellationToken));
            await ReplaceAsync(Diagnostics, await _bridgeControlService.RunDiagnosticsAsync(Settings, cancellationToken));
            NotifyCollectionStateChanged();
            await RefreshLocalSummariesAsync();
            LastCommandMessage = "Diagnostics checks completed.";
        });
    }

    public async Task StartBridgeAsync(CancellationToken cancellationToken = default)
    {
        await RunCommandAsync(() => _bridgeControlService.StartBridgeAsync(cancellationToken));
    }

    public async Task StopBridgeAsync(CancellationToken cancellationToken = default)
    {
        await RunCommandAsync(() => _bridgeControlService.StopBridgeAsync(cancellationToken));
    }

    public async Task RestartBridgeAsync(CancellationToken cancellationToken = default)
    {
        await RunCommandAsync(() => _bridgeControlService.RestartBridgeAsync(cancellationToken));
    }

    public async Task RefreshPairingAsync(CancellationToken cancellationToken = default)
    {
        await RunBusyAsync(async () =>
        {
            var result = await _bridgeControlService.RefreshPairingAsync(cancellationToken);
            LastCommandMessage = result.Message;
            await SetPairingAsync(_bridgeControlService.ReadPairingDisplay(result.RawOutput, result.Message));
            TrustedDevices = _bridgeControlService.ReadTrustedDeviceSummary();
            CodexRuntime = _bridgeControlService.ReadCodexRuntimeSummary(Settings);
            Status = await _bridgeControlService.GetStatusAsync(cancellationToken);
        });
    }

    public async Task ResetPairingAsync(CancellationToken cancellationToken = default)
    {
        await RunBusyAsync(async () =>
        {
            var result = await _bridgeControlService.ResetPairingAsync(cancellationToken);
            LastCommandMessage = result.Message;
            await SetPairingAsync(PairingDisplay.Empty with { Message = result.Message });
            TrustedDevices = _bridgeControlService.ReadTrustedDeviceSummary();
            CodexRuntime = _bridgeControlService.ReadCodexRuntimeSummary(Settings);
            Status = await _bridgeControlService.GetStatusAsync(cancellationToken);
        });
    }

    public async Task ResumeLastThreadAsync(CancellationToken cancellationToken = default)
    {
        await RunCommandAsync(() => _bridgeControlService.ResumeLastThreadAsync(cancellationToken));
    }

    public async Task ResumeSelectedThreadAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedThread is null)
        {
            LastCommandMessage = "Select a thread first.";
            return;
        }

        await RunCommandAsync(() => _bridgeControlService.ResumeThreadAsync(SelectedThread, cancellationToken));
    }

    public async Task SaveSettingsAsync(CancellationToken cancellationToken = default)
    {
        await RunBusyAsync(async () =>
        {
            var validation = _settingsValidator.Validate(Settings);
            SettingsValidationMessage = validation.Message;
            if (!validation.IsValid)
            {
                LastCommandMessage = validation.Message;
                return;
            }

            await _bridgeControlService.SaveSettingsAsync(Settings, cancellationToken);
            await RefreshLocalSummariesAsync();
            await ReplaceAsync(Threads, await _bridgeControlService.GetRecentThreadsAsync(cancellationToken));
            await ReplaceAsync(Diagnostics, await _bridgeControlService.GetDiagnosticsAsync(cancellationToken));
            NotifyCollectionStateChanged();
            LastCommandMessage = "Settings saved.";
            ThemeChanged?.Invoke(Settings.Theme);
            RefreshSettingsChanged?.Invoke(Settings);
        });
    }

    public async Task TestRelayAsync(CancellationToken cancellationToken = default)
    {
        await RunBusyAsync(async () =>
        {
            var validation = _settingsValidator.Validate(Settings);
            SettingsValidationMessage = validation.Message;
            if (!validation.IsValid)
            {
                LastCommandMessage = validation.Message;
                RelayProbeMessage = validation.Message;
                return;
            }

            var result = await _bridgeControlService.TestRelayAsync(Settings, cancellationToken);
            RelayProbeMessage = result.Message;
            LastCommandMessage = result.Message;
        });
    }

    public void OpenStateDirectory()
    {
        _localSystemService.OpenPath(Settings.StateDirectory);
    }

    public void OpenSessionsDirectory()
    {
        _localSystemService.OpenPath(Settings.SessionsDirectory);
    }

    public void OpenDiagnostic(DiagnosticEntry? diagnostic)
    {
        if (diagnostic is null)
        {
            return;
        }

        if (File.Exists(diagnostic.Detail))
        {
            _localSystemService.RevealFile(diagnostic.Detail);
            return;
        }

        if (Directory.Exists(diagnostic.Detail))
        {
            _localSystemService.OpenPath(diagnostic.Detail);
        }
    }

    public string BuildDiagnosticBundle()
    {
        return DiagnosticBundleBuilder.Build(
            Status,
            Settings,
            Pairing,
            TrustedDevices,
            CodexRuntime,
            Diagnostics.ToArray());
    }

    public string SelectedDiagnosticDetail => SelectedDiagnostic?.Detail ?? "";

    public void ReportCommandError(Exception exception)
    {
        StartupDiagnostics.WriteException("ShellViewModel.Command", exception);
        var message = string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;
        LastCommandMessage = $"Command failed: {message}";
        Status = Status with { LastError = message };
    }

    private async Task RunCommandAsync(Func<Task<BridgeCommandResult>> action)
    {
        await RunBusyAsync(async () =>
        {
            var result = await action();
            LastCommandMessage = result.Message;
            Status = await _bridgeControlService.GetStatusAsync();
            await SetPairingAsync(_bridgeControlService.ReadPairingDisplay(result.RawOutput, result.Message));
        });
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            await action();
        }
        catch (OperationCanceledException)
        {
            LastCommandMessage = "Command canceled.";
        }
        catch (Exception ex)
        {
            ReportCommandError(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static Task ReplaceAsync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        target.Clear();
        foreach (var item in source)
        {
            target.Add(item);
        }
        return Task.CompletedTask;
    }

    private void NotifyCollectionStateChanged()
    {
        OnPropertyChanged(nameof(ThreadsEmptyVisibility));
        OnPropertyChanged(nameof(DiagnosticsEmptyVisibility));
    }

    private async Task RefreshLocalSummariesAsync()
    {
        await SetPairingAsync(_bridgeControlService.ReadPairingDisplay());
        TrustedDevices = _bridgeControlService.ReadTrustedDeviceSummary();
        CodexRuntime = _bridgeControlService.ReadCodexRuntimeSummary(Settings);
    }

    private async Task SetPairingAsync(PairingDisplay pairing)
    {
        Pairing = pairing;
        PairingQrImage = pairing.QrPng is null ? null : await CreateBitmapImageAsync(pairing.QrPng);
    }

    private static async Task<BitmapImage> CreateBitmapImageAsync(byte[] png)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.AsBuffer());
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }

    private void ValidateSettings()
    {
        SettingsValidationMessage = _settingsValidator.Validate(Settings).Message;
    }
}
