using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Porthole.Data;
using Porthole.Rfb;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Porthole.UI;

/// <summary>
/// Remote files being dragged out. Nothing is copied until they're dropped: Windows then reads each
/// file through a stream, and shows its own progress window.
/// </summary>
public sealed class VirtualFiles(IRemoteFiles sftp, IReadOnlyList<RemoteFile> selection, Action<string> failed)
    : ComDataObject, VirtualFiles.IAsyncCapability
{
    private static readonly short Descriptor = Format("FileGroupDescriptorW"), Contents = Format("FileContents"),
        Preferred = Format("Preferred DropEffect");
    private const int NotImplemented = unchecked((int)0x80004001), BadFormat = unchecked((int)0x80040064), Fail = unchecked((int)0x80004005);

    private List<(RemoteFile File, string Local)>? _files;
    private bool _busy;

    /// <summary>Runs the drag. Returns once the files are dropped, which may be before they're copied.</summary>
    public void Drag() => DoDragDrop(this, new Source(), 1 /* copy */, out _);

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        int problem = QueryGetData(ref format);
        if (problem != 0) Marshal.ThrowExceptionForHR(problem);
        try
        {
            if (format.cfFormat == Preferred)
            {
                medium.tymed = TYMED.TYMED_HGLOBAL;
                medium.unionmember = Global([1, 0, 0, 0]);
                return;
            }
            _files ??= FileCopy.Expand(sftp, selection);
            if (format.cfFormat == Descriptor)
            {
                medium.tymed = TYMED.TYMED_HGLOBAL;
                medium.unionmember = Global(Describe(_files));
                return;
            }
            if (format.lindex < 0 || format.lindex >= _files.Count) Marshal.ThrowExceptionForHR(unchecked((int)0x80040068));
            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject<FileStreamOut, IStream>(new FileStreamOut(sftp, _files[format.lindex].File, failed));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            failed(e.Message);
            throw new COMException(e.Message, Fail);
        }
    }

    private static byte[] Describe(List<(RemoteFile File, string Local)> files)
    {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write(files.Count);
        foreach (var (file, local) in files)
        {
            if (local.Length > 259) throw new IOException("Some of these paths are too long to drag. Use Save to Downloads instead.");
            w.Write(0x4004 | (file.IsFolder ? 0 : 0x40) | (file.Modified.Year > 1980 ? 0x20 : 0)); // progress, attributes, size, time
            w.Write(new byte[32]);
            w.Write(file.IsFolder ? 0x10 : 0x80);
            w.Write(new byte[16]);
            w.Write(file.Modified.Year > 1980 ? file.Modified.ToFileTime() : 0);
            w.Write((int)(file.Size >> 32));
            w.Write((int)file.Size);
            var name = new byte[520];
            Encoding.Unicode.GetBytes(local, name);
            w.Write(name);
        }
        return m.ToArray();
    }

    private static IntPtr Global(byte[] data)
    {
        IntPtr p = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, p, data.Length);
        return p;
    }

    private static short Format(string name) => (short)System.Windows.DataFormats.GetDataFormat(name).Id;

    public int QueryGetData(ref FORMATETC f)
    {
        if (f.dwAspect != DVASPECT.DVASPECT_CONTENT) return BadFormat;
        if (f.cfFormat == Contents) return (f.tymed & TYMED.TYMED_ISTREAM) != 0 ? 0 : BadFormat;
        return (f.cfFormat == Descriptor || f.cfFormat == Preferred) && (f.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : BadFormat;
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
        FORMATETC Make(short format, TYMED type) => new() { cfFormat = format, tymed = type, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1 };
        FORMATETC[] all = [Make(Descriptor, TYMED.TYMED_HGLOBAL), Make(Contents, TYMED.TYMED_ISTREAM), Make(Preferred, TYMED.TYMED_HGLOBAL)];
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)all.Length, all, out var result));
        return result;
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => Marshal.ThrowExceptionForHR(BadFormat);
    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut) { formatOut = default; return NotImplemented; }
    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) => Marshal.ThrowExceptionForHR(NotImplemented);
    public int DAdvise(ref FORMATETC f, ADVF advf, IAdviseSink sink, out int connection) { connection = 0; return unchecked((int)0x80040003); }
    public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(unchecked((int)0x80040003));
    public int EnumDAdvise(out IEnumSTATDATA? e) { e = null; return unchecked((int)0x80040003); }

    // Lets Explorer copy on its own thread, so neither window freezes.
    void IAsyncCapability.SetAsyncMode(bool on) { }
    void IAsyncCapability.GetAsyncMode(out bool on) => on = true;
    void IAsyncCapability.StartOperation(IBindCtx? reserved) => _busy = true;
    void IAsyncCapability.InOperation(out bool busy) => busy = _busy;
    void IAsyncCapability.EndOperation(int result, IBindCtx? reserved, uint effects) => _busy = false;

    private sealed class FileStreamOut(IRemoteFiles sftp, RemoteFile file, Action<string> failed) : IStream
    {
        private Stream? _from;
        private byte[] _buffer = [];
        private bool _ended;

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int total = 0;
            try
            {
                if (_ended) cb = 0; // Windows reads once more after the end
                _from ??= sftp.OpenRead(file);
                if (_buffer.Length < cb) _buffer = new byte[cb];
                total = _from.ReadAtLeast(_buffer.AsSpan(0, cb), cb, false);
                Array.Copy(_buffer, pv, total);
                if (total < cb)
                {
                    _ended = true;
                    _from.Dispose();
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                failed($"{file.Name} wasn't copied. {e.Message}");
                throw new COMException(e.Message, Fail);
            }
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, total);
        }

        public void Seek(long move, int origin, IntPtr newPosition)
        {
            long now = _from?.Position ?? 0;
            long to = origin switch { 0 => move, 1 => now + move, _ => file.Size + move };
            if (to == 0 && now != 0)
            {
                _from!.Dispose();
                _from = null;
                _ended = false;
            }
            else if (to != now) Marshal.ThrowExceptionForHR(NotImplemented);
            if (newPosition != IntPtr.Zero) Marshal.WriteInt64(newPosition, to);
        }

        public void Stat(out STATSTG stat, int flags) =>
            stat = new STATSTG { type = 2, cbSize = file.Size, pwcsName = (flags & 1) != 0 ? null! : file.Name };

        public void Write(byte[] pv, int cb, IntPtr written) => throw new NotImplementedException();
        public void SetSize(long size) => throw new NotImplementedException();
        public void CopyTo(IStream to, long cb, IntPtr read, IntPtr written) => throw new NotImplementedException();
        public void Commit(int flags) { }
        public void Revert() { }
        public void LockRegion(long offset, long cb, int type) => throw new NotImplementedException();
        public void UnlockRegion(long offset, long cb, int type) => throw new NotImplementedException();
        public void Clone(out IStream copy) => throw new NotImplementedException();
    }

    private sealed class Source : IDropSource
    {
        public int QueryContinueDrag(bool escape, int keys) => escape ? 0x40101 : (keys & 1) == 0 ? 0x40100 : 0;
        public int GiveFeedback(int effect) => 0x40102;
    }

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escape, int keys);
        [PreserveSig] int GiveFeedback(int effect);
    }

    [ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAsyncCapability
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool on);
        void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool on);
        void StartOperation(IBindCtx? reserved);
        void InOperation([MarshalAs(UnmanagedType.Bool)] out bool busy);
        void EndOperation(int result, IBindCtx? reserved, uint effects);
    }

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(ComDataObject data, IDropSource source, int allowed, out int effect);

    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint count, [MarshalAs(UnmanagedType.LPArray)] FORMATETC[] formats, out IEnumFORMATETC result);
}
