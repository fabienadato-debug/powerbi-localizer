namespace PowerBiLocalizer.Api;

public sealed class LocalStorage : IDisposable
{
    private readonly FileStream lease;
    public string Root { get; }
    public LocalStorage(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        lease = new FileStream(Path.Combine(Root, "service.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public void Dispose() => lease.Dispose();
}
