using System.IO;
using System.Text;
using Porthole.Rfb;

namespace Porthole.Data;

/// <summary>Copies files and folders to and from the remote computer. Never replaces anything.</summary>
public static class FileCopy
{
    private static readonly char Slash = Path.DirectorySeparatorChar;

    /// <summary>Folder used when the Mac won't let SSH write to its desktop.</summary>
    public const string Fallback = "Porthole";

    /// <summary>The remote desktop folder, or ~/Porthole if SSH isn't allowed to write to it.</summary>
    public static string DropFolder(IRemoteFiles sftp)
    {
        string desktop = RemotePath.Join(sftp.Home, "Desktop");
        // macOS hides Desktop from SSH until "Allow full disk access for remote users" is on. Only trying tells.
        string probe = RemotePath.Join(desktop, ".porthole-" + Guid.NewGuid().ToString("N"));
        try
        {
            sftp.List(desktop);
            // Cancelled on purpose: creates the file, then removes it.
            try { sftp.Upload(Stream.Null, probe, _ => { }, new CancellationToken(true)); } catch (OperationCanceledException) { }
            return desktop;
        }
        catch (RemoteFileException) { }
        string folder = RemotePath.Join(sftp.Home, Fallback);
        if (!sftp.Exists(folder)) sftp.MakeFolder(folder);
        return folder;
    }

    public static long Measure(IEnumerable<string> paths) => paths.Sum(p =>
        Directory.Exists(p) ? Walk(new DirectoryInfo(p)).OfType<FileInfo>().Sum(f => f.Length) : new FileInfo(p).Length);

    /// <summary>A folder's contents, parents first, not following links out of it.</summary>
    private static IEnumerable<FileSystemInfo> Walk(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget != null) continue;
            yield return entry;
            if (entry is DirectoryInfo d)
                foreach (var inner in Walk(d)) yield return inner;
        }
    }

    public static void Upload(IRemoteFiles sftp, IEnumerable<string> paths, string folder, Action<string, long> progress, CancellationToken cancel)
    {
        foreach (string path in paths)
        {
            string target = Free(RemotePath.Join(folder, Path.GetFileName(path.TrimEnd(Slash))), Directory.Exists(path), sftp.Exists, '/');
            if (!Directory.Exists(path)) { Send(new FileInfo(path), target); continue; }
            sftp.MakeFolder(target);
            foreach (var entry in Walk(new DirectoryInfo(path)))
            {
                cancel.ThrowIfCancellationRequested();
                string to = target + "/" + Path.GetRelativePath(path, entry.FullName).Replace(Slash, '/');
                if (entry is DirectoryInfo) sftp.MakeFolder(to);
                else Send((FileInfo)entry, to);
            }
        }

        void Send(FileInfo file, string to)
        {
            using var from = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            progress(file.Name, 0);
            sftp.Upload(from, to, n => progress(file.Name, n), cancel);
        }
    }

    /// <summary>Deletes files and folders for good. Links are removed, not followed.</summary>
    public static void Delete(IRemoteFiles sftp, IEnumerable<RemoteFile> files, Action<string, long> progress, CancellationToken cancel)
    {
        foreach (var f in files)
        {
            cancel.ThrowIfCancellationRequested();
            progress(f.Name, 0);
            if (!f.IsFolder || f.IsLink) { sftp.DeleteFile(f.Path); continue; }
            Delete(sftp, sftp.List(f.Path), progress, cancel);
            sftp.DeleteFolder(f.Path);
        }
    }

    /// <summary>Everything in the selection, with safe local paths relative to where it will be saved.</summary>
    public static List<(RemoteFile File, string Local)> Expand(IRemoteFiles sftp, IEnumerable<RemoteFile> selection)
    {
        var all = new List<(RemoteFile, string)>();
        void Add(IEnumerable<RemoteFile> files, string parent)
        {
            // A Mac can have names that only differ in ways Windows can't show; keep them all.
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                string local = Path.Combine(parent, Free(SafeName(f.Name), f.IsFolder, used.Contains, Slash));
                used.Add(Path.GetFileName(local));
                if (f.IsFolder && f.IsLink && parent.Length > 0) continue; // could loop
                all.Add((f, local));
                if (f.IsFolder) Add(sftp.List(f.Path), local);
            }
        }
        Add(selection, "");
        return all;
    }

    public static List<string> Save(IRemoteFiles sftp, List<(RemoteFile File, string Local)> files, string folder, Action<string, long> progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(folder);
        var renamed = new Dictionary<string, string>();
        foreach (var (file, local) in files)
        {
            cancel.ThrowIfCancellationRequested();
            int slash = local.IndexOf(Slash);
            string top = slash < 0 ? local : local[..slash];
            if (!renamed.TryGetValue(top, out string? root))
                renamed[top] = root = Free(Path.Combine(folder, top), file.IsFolder, p => File.Exists(p) || Directory.Exists(p), Slash);
            string to = root + (slash < 0 ? "" : local[slash..]);
            if (file.IsFolder) { Directory.CreateDirectory(to); continue; }
            bool done = false;
            using (var output = new FileStream(to, FileMode.CreateNew))
                try
                {
                    progress(file.Name, 0);
                    using var input = sftp.OpenRead(file);
                    var buffer = new byte[65536];
                    for (int n; (n = input.Read(buffer)) > 0;)
                    {
                        cancel.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, n);
                        progress(file.Name, n);
                    }
                    done = true;
                }
                finally
                {
                    if (!done)
                    {
                        output.Dispose();
                        File.Delete(to);
                    }
                }
            if (file.Modified.Year > 1980) File.SetLastWriteTime(to, file.Modified);
        }
        return [.. renamed.Values];
    }

    /// <summary>Adds a number to the name until it's one that isn't taken.</summary>
    private static string Free(string path, bool folder, Func<string, bool> taken, char separator)
    {
        if (!taken(path)) return path;
        int dot = folder ? -1 : path.LastIndexOf('.');
        if (dot <= path.LastIndexOf(separator) + 1) dot = path.Length;
        for (int i = 2; ; i++)
        {
            string next = $"{path[..dot]} {i}{path[dot..]}";
            if (!taken(next)) return next;
        }
    }

    /// <summary>
    /// A remote file name made safe to use here. Names come from the other computer, so this is also
    /// what stops one like "..\..\x" from landing outside the chosen folder.
    /// </summary>
    public static string SafeName(string name)
    {
        var safe = new StringBuilder(name.Normalize());
        foreach (char c in Path.GetInvalidFileNameChars()) safe.Replace(c, '_');
        string s = safe.ToString().TrimEnd(' ', '.');
        if (s.Length == 0) s = "_";
        string stem = s.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]))
            s = "_" + s;
        return s.Length <= 200 ? s : s[..200].TrimEnd(' ', '.');
    }
}
