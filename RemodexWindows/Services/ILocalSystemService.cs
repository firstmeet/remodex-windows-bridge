namespace RemodexWindows.Services;

public interface ILocalSystemService
{
    void OpenPath(string path);

    void OpenUri(Uri uri);

    void RevealFile(string path);

    void WakeDisplay();

    void KeepDisplayAwake();

    void ClearKeepAwake();
}
