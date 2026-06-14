using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemodexWindows.Services;

public sealed class LocalSystemService : ILocalSystemService
{
    public void OpenPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var target = Directory.Exists(path)
            ? path
            : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true,
        });
    }

    public void OpenUri(Uri uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
    }

    public void RevealFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            OpenPath(path);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            ArgumentList = { "/select,", path },
            UseShellExecute = true,
        });
    }

    public void WakeDisplay()
    {
        SetThreadExecutionState(
            ExecutionState.EsSystemRequired |
            ExecutionState.EsDisplayRequired);
    }

    public void KeepDisplayAwake()
    {
        SetThreadExecutionState(
            ExecutionState.EsContinuous |
            ExecutionState.EsSystemRequired |
            ExecutionState.EsDisplayRequired);
    }

    public void ClearKeepAwake()
    {
        SetThreadExecutionState(ExecutionState.EsContinuous);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    [Flags]
    private enum ExecutionState : uint
    {
        EsContinuous = 0x80000000,
        EsSystemRequired = 0x00000001,
        EsDisplayRequired = 0x00000002,
    }
}
