using SharpSevenZip.Exceptions;
using System.Runtime.InteropServices;
using System.Collections.ObjectModel;
using System.Threading;

namespace SharpSevenZip;

public sealed partial class SharpSevenZipExtractor
{
    /// <summary>
    /// Creates a preview reader over a caller-owned stream, retaining the source
    /// path for the existing additional-volume lookup. The caller closes the stream.
    /// Additional volumes retain the library's default sharing behavior.
    /// </summary>
    /// <param name="archiveStream">Readable, seekable preview stream.</param>
    /// <param name="archivePath">Original archive path for volume discovery.</param>
    /// <returns>A preview extractor owned by the caller.</returns>
    public static SharpSevenZipExtractor FromPreviewStream(Stream archiveStream, string archivePath)
    {
        return new SharpSevenZipExtractor(archiveStream, "", leaveOpen: true)
        {
            _fileName = archivePath
        };
    }
    [DllImport("ole32.dll")]
    private static extern unsafe int PropVariantClear(PropVariant* value);

    /// <summary>Reads a bounded collection of paths without populating the full metadata cache.</summary>
    /// <param name="maximumCount">Maximum number of paths to return.</param>
    /// <param name="totalCount">Total archive entry count.</param>
    /// <param name="cancellationToken">Cancels between native calls.</param>
    /// <returns>The first entry paths in archive order.</returns>
    [CLSCompliant(false)]
    public ReadOnlyCollection<string> GetFileNames(
        int maximumCount, out uint totalCount, CancellationToken cancellationToken = default)
    {
        if (maximumCount < 0) throw new ArgumentOutOfRangeException(nameof(maximumCount));
        var names = new List<string>();
        VisitFileNames(name => { names.Add(name); return true; }, (uint)maximumCount, out totalCount, cancellationToken);
        return new ReadOnlyCollection<string>(names);
    }

    /// <summary>
    /// Visits paths until the callback returns false, without populating full
    /// per-entry metadata. Opening can still parse/decode the whole native directory.
    /// </summary>
    /// <param name="acceptName">Accepts one path; false stops enumeration immediately.</param>
    /// <param name="totalCount">Total archive entry count, including unvisited entries.</param>
    /// <param name="cancellationToken">Cancels between native calls.</param>
    [CLSCompliant(false)]
    public void ReadFileNames(Func<string, bool> acceptName, out uint totalCount,
        CancellationToken cancellationToken = default)
    {
        if (acceptName == null) throw new ArgumentNullException(nameof(acceptName));
        VisitFileNames(acceptName, uint.MaxValue, out totalCount, cancellationToken);
    }

    private void VisitFileNames(Func<string, bool> acceptName, uint maximumCount,
        out uint totalCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DisposedCheck();
        totalCount = 0;
        bool ownsOpen = !_opened;
        IInStream archiveStream = GetArchiveStream(ownsOpen);
        try
        {
            if (!OpenArchive(archiveStream, GetArchiveOpenCallback()))
                throw new SharpSevenZipArchiveException();
            cancellationToken.ThrowIfCancellationRequested();
            totalCount = _archive!.GetNumberOfItems();
            uint count = Math.Min(maximumCount, totalCount);
            var value = new PropVariant();
            for (uint index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool keepReading;
                try
                {
                    _archive.GetProperty(index, ItemPropId.Path, ref value);
                    keepReading = acceptName(NativeMethods.SafeCast(value, "[no name]")!);
                }
                finally { unsafe { PropVariantClear(&value); } }
                if (!keepReading) break;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            if (ownsOpen)
            {
                try { _archive!.Close(); }
                finally
                {
                    _opened = false;
                    (archiveStream as IDisposable)?.Dispose();
                    _archiveStream = null;
                }
            }
        }
    }
}
