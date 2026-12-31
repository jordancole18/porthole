using System.IO;

namespace Porthole.Rfb;

public sealed record RemoteFile(string Path, string Name, bool IsFolder, bool IsLink, long Size, DateTime Modified);

/// <summary>A connection to another computer's files. Paths use forward slashes. Safe to use from several threads.</summary>
public interface IRemoteFiles : IDisposable
{
    /// <summary>The folder the login starts in.</summary>
    string Home { get; }
    string RealPath(string path);
    List<RemoteFile> List(string folder);
    bool Exists(string path);
    void MakeFolder(string path);
    void Rename(string from, string to);
    void DeleteFile(string path);
    /// <summary>Deletes an empty folder.</summary>
    void DeleteFolder(string path);
    /// <summary>Sends a file. Fails rather than replace one, and removes a part-sent file.</summary>
    void Upload(Stream from, string path, Action<long> sent, CancellationToken cancel);
    Stream OpenRead(RemoteFile file);
}

public static class RemotePath
{
    public static string Join(string folder, string name) => folder.EndsWith('/') ? folder + name : folder + "/" + name;

    public static string Parent(string path)
    {
        int slash = path.TrimEnd('/').LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }
}

/// <summary>A file operation the other computer refused.</summary>
public class RemoteFileException(string message) : IOException(message)
{
    public virtual bool NotFound => false;
    public virtual bool Denied => false;
}
