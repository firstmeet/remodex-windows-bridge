using RemodexWindows.Models;
using RemodexWindows.Services;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class LocalStoresTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"remodex-windows-tests-{Guid.NewGuid():N}");

    [Fact]
    public void LocalCodexThreadStoreReadsRecentJsonlSessions()
    {
        var sessions = Path.Combine(_root, "sessions", "2026", "06", "14");
        Directory.CreateDirectory(sessions);
        var first = Path.Combine(sessions, "thread-a.jsonl");
        var second = Path.Combine(sessions, "thread-b.jsonl");
        File.WriteAllText(first, """
        {"title":"Fix Windows service","cwd":"D:\\works\\remodex","state":"completed"}
        """);
        File.WriteAllText(second, """
        {"name":"Pairing retry","workingDirectory":"D:\\works\\other","status":"running"}
        """);
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(second, DateTime.UtcNow);

        var store = new LocalCodexThreadStore(Path.Combine(_root, "sessions"));
        var threads = store.ReadRecentThreads();

        Assert.Equal(2, threads.Count);
        Assert.Equal("Pairing retry", threads[0].Title);
        Assert.Equal("running", threads[0].State);
        Assert.Equal(@"D:\works\other", threads[0].Cwd);
        Assert.Equal("Fix Windows service", threads[1].Title);
    }

    [Fact]
    public void LocalCodexThreadStoreReadsThreadIdAndCwdFromRolloutSessionMeta()
    {
        var sessions = Path.Combine(_root, "sessions", "2026", "06", "15");
        Directory.CreateDirectory(sessions);
        File.WriteAllText(Path.Combine(sessions, "rollout-2026-06-15T20-00-00-thread-current.jsonl"), """
        {"type":"session_meta","payload":{"id":"thread-current","cwd":"D:\\works\\remodex"}}
        {"type":"event_msg","payload":{"type":"user_message","message":"current work"}}
        """);

        var store = new LocalCodexThreadStore(Path.Combine(_root, "sessions"));
        var thread = Assert.Single(store.ReadRecentThreads());

        Assert.Equal("thread-current", thread.ThreadId);
        Assert.Equal(@"D:\works\remodex", thread.Cwd);
    }

    [Fact]
    public void LocalDiagnosticLogStoreRedactsRelaySessionIdentifiers()
    {
        var logs = Path.Combine(_root, ".remodex", "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "bridge.stdout.log"),
            "connected /relay/live-session-123456789 sessionId: live-session-123456789");

        var store = new LocalDiagnosticLogStore(Path.Combine(_root, ".remodex"));
        var diagnostics = store.ReadLogDiagnostics();

        var detail = Assert.Single(diagnostics).Detail;
        Assert.DoesNotContain("live-session-123456789", detail);
        Assert.Contains("/relay/[session]", detail);
        Assert.Contains("sessionId: [redacted]", detail);
    }

    [Fact]
    public void LocalThreadActivationReadsRememberedThreadAndOpensCodexUri()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        Directory.CreateDirectory(stateRoot);
        File.WriteAllText(Path.Combine(stateRoot, "last-thread.json"), """
        {
          "threadId": "thread with/slash",
          "source": "phone",
          "updatedAt": "2026-06-14T12:00:00Z"
        }
        """);
        var system = new RecordingLocalSystemService();
        var service = new LocalCodexThreadActivationService(stateRoot, system);

        var remembered = service.ReadLastActiveThread();
        var result = service.OpenLastActiveThread();

        Assert.NotNull(remembered);
        Assert.Equal("thread with/slash", remembered.ThreadId);
        Assert.Equal("phone", remembered.Cwd);
        Assert.True(result.Ok);
        Assert.Equal("codex://threads/thread%20with%2Fslash", Assert.Single(system.OpenedUris).AbsoluteUri);
    }

    [Fact]
    public void LocalThreadActivationReportsMissingRememberedThread()
    {
        var system = new RecordingLocalSystemService();
        var service = new LocalCodexThreadActivationService(Path.Combine(_root, ".remodex"), system);

        var result = service.OpenLastActiveThread();

        Assert.False(result.Ok);
        Assert.Contains("No remembered Remodex thread", result.Message);
        Assert.Empty(system.OpenedUris);
    }

    [Fact]
    public void LocalThreadActivationOpensSelectedThread()
    {
        var system = new RecordingLocalSystemService();
        var service = new LocalCodexThreadActivationService(Path.Combine(_root, ".remodex"), system);

        var result = service.OpenThread(new ThreadSummary(
            "Title",
            "thread-123",
            @"D:\works\remodex",
            "saved",
            DateTimeOffset.Parse("2026-06-14T12:00:00Z")));

        Assert.True(result.Ok);
        Assert.Equal("codex://threads/thread-123", Assert.Single(system.OpenedUris).AbsoluteUri);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class RecordingLocalSystemService : ILocalSystemService
    {
        public List<Uri> OpenedUris { get; } = [];

        public void OpenPath(string path) { }

        public void OpenUri(Uri uri)
        {
            OpenedUris.Add(uri);
        }

        public void RevealFile(string path) { }

        public void WakeDisplay() { }

        public void KeepDisplayAwake() { }

        public void ClearKeepAwake() { }
    }
}
