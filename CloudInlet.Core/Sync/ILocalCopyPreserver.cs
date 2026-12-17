namespace CloudInlet.Core.Sync;

/// <summary>Detach an already resident file without downloading a deleted version.</summary>
public interface ILocalCopyPreserver
{
    void KeepLocal(string path);
}
