using SharpSevenZip.EventArguments;
using SharpSevenZip.Exceptions;
using SharpSevenZip.Lzma;
using SharpSevenZip.Sdk.Compression.Lzma;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SharpSevenZip;

/// <summary>
/// Class to unpack data from archives supported by 7-Zip.
/// </summary>
/// <example>
/// using (var extr = new SharpSevenZipExtractor(@"C:\Test.7z"))
/// {
///     extr.ExtractArchive(@"C:\TestDirectory");
/// }
/// </example>
public sealed partial class SharpSevenZipExtractor
        : SharpSevenZipBase, IDisposable
{
    private List<ArchiveFileInfo>? _archiveFileData;
    private IInArchive? _archive;
    private IInStream? _archiveStream;
    private int _offset;
    private ArchiveOpenCallback? _openCallback;
    private string? _fileName;
    private Stream? _inStream;
    private long? _packedSize;
    private long? _unpackedSize;
    private uint? _filesCount;
    private bool? _isSolid;
    private ArchiveErrorFlags _errorFlags;
    private ArchiveErrorFlags _warningFlags;
    private string? _errorMessage;
    private string? _warningMessage;
    private bool _opened;
    private bool _disposed;
    private InArchiveFormat _format = InArchiveFormat.None;
    private InArchiveFormat _containerFormat = InArchiveFormat.None;
    private bool _isExecutable;
    private ReadOnlyCollection<ArchiveFileInfo>? _archiveFileInfoCollection;
    private ReadOnlyCollection<ArchiveProperty>? _archiveProperties;
    private ReadOnlyCollection<string>? _volumeFileNames;
    private bool _leaveOpen;
    private readonly ulong _decompressionMemoryBudget;

    /// <summary>
    /// This is used to lock possible Dispose() calls.
    /// </summary>
    private bool _asynchronousDisposeLock;

    #region Constructors

    /// <summary>
    /// General initialization function.
    /// </summary>
    /// <param name="archiveFullName">The archive file name.</param>
    private void Init(string archiveFullName)
    {
        _fileName = archiveFullName;
        // When the format was supplied by the caller (e.g. via a prior
        // SharpSevenZipArchiveFormat.TryCheckFormat probe), reuse its detection result
        // instead of scanning the signature a second time. _offset and _isExecutable were
        // seeded together with _format, so the PE re-check below stays faithful.
        var isExecutable = _isExecutable;

        if (_format == InArchiveFormat.None)
        {
            _format = FileChecker.CheckSignature(archiveFullName, out _offset, out isExecutable, out _containerFormat);
            _isExecutable = isExecutable;
        }

        PreserveDirectoryStructure = true;
        SharpSevenZipLibraryManager.LoadLibrary(this, _format);

        try
        {
            _archive = SharpSevenZipLibraryManager.InArchive(_format, this);
        }
        catch (SharpSevenZipLibraryException)
        {
            SharpSevenZipLibraryManager.FreeLibrary(this, _format);
            throw;
        }

        var container = ContainerFallbackFormat();

        if (container != InArchiveFormat.None && !Check())
        {
            CommonDispose();

            // The offset belongs to the embedded archive the signature scan believed it
            // had found. Falling back means that guess was wrong, so the file has to be
            // read from its own start again - otherwise the handler is handed a stream
            // beginning in the middle of the container and cannot open it.
            _offset = 0;
            _format = container;
            _containerFormat = InArchiveFormat.None;
            SharpSevenZipLibraryManager.LoadLibrary(this, _format);

            try
            {
                _archive = SharpSevenZipLibraryManager.InArchive(_format, this);
            }
            catch (SharpSevenZipLibraryException)
            {
                SharpSevenZipLibraryManager.FreeLibrary(this, _format);
                throw;
            }
        }
    }

    /// <summary>
    /// General initialization function.
    /// </summary>
    /// <param name="stream">The stream to read the archive from.</param>
    private void Init(Stream stream)
    {
        ValidateStream(stream);
        var isExecutable = _isExecutable;

        if (_format == InArchiveFormat.None)
        {
            _format = FileChecker.CheckSignature(stream, out _offset, out isExecutable, out _containerFormat);
            _isExecutable = isExecutable;
        }

        PreserveDirectoryStructure = true;
        SharpSevenZipLibraryManager.LoadLibrary(this, _format);

        try
        {
            _inStream = new ArchiveEmulationStreamProxy(stream, _offset, _leaveOpen);
            _packedSize = stream.Length;
            _archive = SharpSevenZipLibraryManager.InArchive(_format, this);
        }
        catch (SharpSevenZipLibraryException)
        {
            SharpSevenZipLibraryManager.FreeLibrary(this, _format);
            throw;
        }

        var container = ContainerFallbackFormat();

        if (container != InArchiveFormat.None && !Check())
        {
            CommonDispose();

            // See Init(string): the offset described a suspected embedded archive that
            // turned out not to be one, so the handler must start at byte zero.
            _offset = 0;
            _format = container;
            _containerFormat = InArchiveFormat.None;
            SharpSevenZipLibraryManager.LoadLibrary(this, _format);

            try
            {
                _inStream = new ArchiveEmulationStreamProxy(stream, _offset, _leaveOpen);
                _packedSize = stream.Length;
                _archive = SharpSevenZipLibraryManager.InArchive(_format, this);
            }
            catch (SharpSevenZipLibraryException)
            {
                SharpSevenZipLibraryManager.FreeLibrary(this, _format);
                throw;
            }
        }
    }

    /// <summary>
    /// The format to fall back to when the one the embedded-archive scan chose will not open,
    /// or <see cref="InArchiveFormat.None"/> when nothing was overridden. A caller that only
    /// supplies <see cref="ArchiveFormatInfo.IsExecutable"/> is saying the same thing about a PE.
    /// </summary>
    private InArchiveFormat ContainerFallbackFormat()
    {
        var container = _containerFormat == InArchiveFormat.None && _isExecutable
            ? InArchiveFormat.PE
            : _containerFormat;

        return container == _format ? InArchiveFormat.None : container;
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveStream">The stream to read the archive from.
    /// Use SharpSevenZipExtractor(string) to extract from disk, though it is not necessary.</param>
    /// <remarks>The archive format is guessed by the signature.</remarks>
    public SharpSevenZipExtractor(Stream archiveStream)
        : this(archiveStream, false)
    {
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveStream">The stream to read the archive from.
    /// Use SharpSevenZipExtractor(string) to extract from disk, though it is not necessary.</param>
    /// <param name="leaveOpen">Leaves the base stream open.</param>
    /// <remarks>The archive format is guessed by the signature.</remarks>
    public SharpSevenZipExtractor(Stream archiveStream, bool leaveOpen)
        : this(archiveStream, leaveOpen, InArchiveFormat.None)
    {
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveStream">The stream to read the archive from.
    /// Use SharpSevenZipExtractor(string) to extract from disk, though it is not necessary.</param>
    /// <param name="leaveOpen">Leaves the base stream open.</param>        
    /// <param name="format">Manual archive format setup. You SHOULD NOT normally specify it this way.
    /// Instead, use SharpSevenZipExtractor(Stream archiveStream), that constructor
    /// automatically detects the archive format.</param>
    public SharpSevenZipExtractor(Stream archiveStream, bool leaveOpen, InArchiveFormat format)
    {
        _leaveOpen = leaveOpen;
        _format = format;
        Init(archiveStream);
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    public SharpSevenZipExtractor(string archiveFullName)
    {
        Init(archiveFullName);
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class from an already probed format.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    /// <param name="formatInfo">The detection result obtained from
    /// <see cref="SharpSevenZipArchiveFormat.TryCheckFormat(string, out ArchiveFormatInfo)"/>.
    /// Reusing it avoids re-reading the archive signature. A <see cref="InArchiveFormat.None"/>
    /// format falls back to automatic detection.</param>
    public SharpSevenZipExtractor(string archiveFullName, ArchiveFormatInfo formatInfo)
    {
        ApplyFormatInfo(formatInfo);
        Init(archiveFullName);
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    /// <param name="format">Manual archive format setup. You SHOULD NOT normally specify it this way.
    /// Instead, use SharpSevenZipExtractor(string archiveFullName), that constructor
    /// automatically detects the archive format.</param>
    public SharpSevenZipExtractor(string archiveFullName, InArchiveFormat format)
    {
        _format = format;
        Init(archiveFullName);
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    public SharpSevenZipExtractor(string archiveFullName, string password)
        : this(archiveFullName, password, 0UL)
    {
    }

    /// <summary>
    /// Opens an archive with an optional memory budget for parallel 7z decompression.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    /// <param name="decompressionMemoryBudget">The 7z decoder's budget in bytes, or zero for its default.
    /// The decoder may still need a larger dictionary to extract some archives.</param>
    [CLSCompliant(false)]
    public SharpSevenZipExtractor(string archiveFullName, string password, ulong decompressionMemoryBudget)
        : base(password)
    {
        _decompressionMemoryBudget = decompressionMemoryBudget;
        Init(archiveFullName);
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class from an already probed format.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    /// <param name="formatInfo">The detection result obtained from
    /// <see cref="SharpSevenZipArchiveFormat.TryCheckFormat(string, out ArchiveFormatInfo)"/>.
    /// Reusing it avoids re-reading the archive signature on every password attempt. A
    /// <see cref="InArchiveFormat.None"/> format falls back to automatic detection.</param>
    public SharpSevenZipExtractor(string archiveFullName, string password, ArchiveFormatInfo formatInfo)
        : base(password)
    {
        ApplyFormatInfo(formatInfo);
        Init(archiveFullName);
    }

    /// <summary>
    /// Seeds the fields the <see cref="Init(string)"/> / <see cref="Init(Stream)"/> detection
    /// step would otherwise compute, so a caller-supplied probe result is reused verbatim.
    /// </summary>
    private void ApplyFormatInfo(ArchiveFormatInfo formatInfo)
    {
        _format = formatInfo.Format;
        _offset = formatInfo.Offset;
        _isExecutable = formatInfo.IsExecutable;
        _containerFormat = formatInfo.ContainerFormat;
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveFullName">The archive full file name.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    /// <param name="format">Manual archive format setup. You SHOULD NOT normally specify it this way.
    /// Instead, use SharpSevenZipExtractor(string archiveFullName, string password), that constructor
    /// automatically detects the archive format.</param>
    public SharpSevenZipExtractor(string archiveFullName, string password, InArchiveFormat format)
        : base(password)
    {
        _format = format;
        Init(archiveFullName);
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveStream">The stream to read the archive from.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    /// <remarks>The archive format is guessed by the signature.</remarks>
    public SharpSevenZipExtractor(Stream archiveStream, string password)
        : this(archiveStream, password, false)
    {
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveStream">The stream to read the archive from.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    /// <param name="leaveOpen">Leaves the base stream open.</param>
    /// <remarks>The archive format is guessed by the signature.</remarks>
    public SharpSevenZipExtractor(Stream archiveStream, string password, bool leaveOpen)
        : this(archiveStream, password, leaveOpen, InArchiveFormat.None)
    {
    }

    /// <summary>
    /// Initializes a new instance of SharpSevenZipExtractor class.
    /// </summary>
    /// <param name="archiveStream">The stream to read the archive from.</param>
    /// <param name="password">Password for an encrypted archive.</param>
    /// <param name="leaveOpen">Leaves the base stream open.</param>
    /// <param name="format">Manual archive format setup. You SHOULD NOT normally specify it this way.
    /// Instead, use SharpSevenZipExtractor(Stream archiveStream, string password), that constructor
    /// automatically detects the archive format.</param>
    public SharpSevenZipExtractor(Stream archiveStream, string password, bool leaveOpen, InArchiveFormat format)
        : base(password)
    {
        _format = format;
        _leaveOpen = leaveOpen;
        Init(archiveStream);
    }

    #endregion

    #region Properties

    /// <summary>
    /// Gets or sets archive full file name
    /// </summary>
    public string? FileName
    {
        get
        {
            DisposedCheck();

            return _fileName;
        }
    }

    /// <summary>
    /// Gets the size of the archive file
    /// </summary>
    public long PackedSize
    {
        get
        {
            DisposedCheck();

            return _packedSize ?? (_fileName != null ?
                       new FileInfo(_fileName).Length :
                       -1);
        }
    }

    /// <summary>
    /// Gets the size of unpacked archive data
    /// </summary>
    public long UnpackedSize
    {
        get
        {
            DisposedCheck();

            if (!_unpackedSize.HasValue)
            {
                return -1;
            }

            return _unpackedSize.Value;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the archive is solid
    /// </summary>
    public bool IsSolid
    {
        get
        {
            DisposedCheck();

            if (!_isSolid.HasValue)
            {
                GetArchiveInfo(true);
            }

            Debug.Assert(_isSolid != null);
            return _isSolid!.Value;
        }
    }

    /// <summary>
    /// Gets the number of files in the archive
    /// </summary>
    [CLSCompliant(false)]
    public uint FilesCount
    {
        get
        {
            DisposedCheck();

            if (!_filesCount.HasValue)
            {
                GetArchiveInfo(true);
            }

            Debug.Assert(_filesCount != null);
            return _filesCount!.Value;
        }
    }

    /// <summary>
    /// Gets archive format
    /// </summary>
    public InArchiveFormat Format
    {
        get
        {
            DisposedCheck();

            return _format;
        }
    }

    /// <summary>
    /// Gets or sets the value indicating whether to preserve the directory structure of extracted files.
    /// </summary>
    public bool PreserveDirectoryStructure { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether extracted files inherit the archive's
    /// Mark-of-the-Web. The default is <c>true</c>.
    /// </summary>
    public bool PropagateMarkOfTheWeb { get; set; } = true;

    #endregion

    /// <summary>
    /// Checked whether the class was disposed.
    /// </summary>
    /// <exception cref="System.ObjectDisposedException" />
    private void DisposedCheck()
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
        {
            throw new ObjectDisposedException("SharpSevenZipExtractor");
        }
#endif

        RecreateInstanceIfNeeded();
    }

    #region Core private functions

    private ArchiveOpenCallback GetArchiveOpenCallback()
    {
        return _openCallback ??= string.IsNullOrEmpty(Password)
            ? new ArchiveOpenCallback(_fileName)
            : new ArchiveOpenCallback(_fileName, Password);
    }

    /// <summary>
    /// Gets the archive input stream.
    /// </summary>
    /// <returns>The archive input wrapper stream.</returns>
    private IInStream GetArchiveStream(bool dispose)
    {
        if (_archiveStream != null)
        {
            if (_archiveStream is DisposeVariableWrapper wrapper)
            {
                wrapper.DisposeStream = dispose;
            }

            return _archiveStream;
        }

        if (_inStream != null)
        {
            _inStream.Seek(0, SeekOrigin.Begin);
            _archiveStream = new InStreamWrapper(_inStream, false);
        }
        else
        {
            if (!_fileName!.EndsWith(".001", StringComparison.OrdinalIgnoreCase))
            {
                _archiveStream = new InStreamWrapper(
                    new ArchiveEmulationStreamProxy(new FileStream(
                        _fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite),
                        _offset, _leaveOpen),
                    dispose);
            }
            else
            {
                _archiveStream = new InMultiStreamWrapper(_fileName, dispose);
                _packedSize = (_archiveStream as InMultiStreamWrapper)?.Length;
            }
        }

        return _archiveStream;
    }

    /// <summary>
    /// Opens the archive.
    /// </summary>       
    /// <param name="archiveStream">The IInStream compliant class instance, that is, the input stream.</param>
    /// <param name="openCallback">The ArchiveOpenCallback instance.</param>
    /// <returns>The HRESULT returned by IInArchive.Open.</returns>
    private unsafe int OpenArchiveInner(IInStream archiveStream, IArchiveOpenCallback openCallback)
    {
        if (_decompressionMemoryBudget != 0 && _format == InArchiveFormat.SevenZip &&
            _archive is ISetProperties properties)
        {
            fixed (char* propertyName = "memuse")
            {
                var name = (IntPtr)propertyName;
                var value = new PropVariant
                {
                    VarType = VarEnum.VT_UI8,
                    UInt64Value = _decompressionMemoryBudget
                };
                // Older 7-Zip libraries may reject memuse and keep their default policy.
                _ = properties.SetProperties((IntPtr)(&name), (IntPtr)(&value), 1);
            }
        }

        ulong checkPos = 1 << 23;

        return _archive!.Open(archiveStream, ref checkPos, openCallback);
    }

    /// <summary>
    /// Opens the archive and throws exceptions if any error occurs.
    /// </summary>
    /// <param name="archiveStream">The IInStream compliant class instance, that is, the input stream.</param>
    /// <param name="openCallback">The ArchiveOpenCallback instance.</param>
    /// <returns>True if Open() succeeds; otherwise, false.</returns>
    private bool OpenArchive(IInStream archiveStream, ArchiveOpenCallback openCallback)
    {
        if (!_opened)
        {
            if (OpenArchiveInner(archiveStream, openCallback) != HResultOk)
            {
                if (!ThrowException(null, new SharpSevenZipArchiveException()))
                {
                    return false;
                }
            }

            _volumeFileNames = new ReadOnlyCollection<string>(openCallback.VolumeFileNames);
            _opened = true;
        }

        return true;
    }

    /// <summary>
    /// Retrieves all information about the archive.
    /// </summary>
    /// <exception cref="SharpSevenZipArchiveException"/>
    private void GetArchiveInfo(bool disposeStream)
    {
        if (_archive == null)
        {
            if (!ThrowException(null, new SharpSevenZipArchiveException()))
            {
                return;
            }
        }
        else
        {
            IInStream archiveStream;

            using ((archiveStream = GetArchiveStream(disposeStream)) as IDisposable)
            {
                var openCallback = GetArchiveOpenCallback();

                if (!_opened)
                {
                    if (!OpenArchive(archiveStream, openCallback))
                    {
                        return;
                    }
                    _opened = !disposeStream;
                }

                _filesCount = _archive.GetNumberOfItems();
                _archiveFileData = new List<ArchiveFileInfo>((int)_filesCount);

                var data = new PropVariant();

                try
                {
                    ReadDiagnostics();

                    if (_filesCount != 0)
                    {
                        #region Getting archive items data

                        for (uint i = 0; i < _filesCount; i++)
                        {
                            try
                            {
                                var fileInfo = new ArchiveFileInfo { Index = (int)i };
                                _archive.GetProperty(i, ItemPropId.Path, ref data);
                                fileInfo.FileName = NativeMethods.SafeCast(data, "[no name]")!;
                                _archive.GetProperty(i, ItemPropId.LastWriteTime, ref data);
                                fileInfo.LastWriteTime = NativeMethods.SafeCast(data, DateTime.Now);
                                _archive.GetProperty(i, ItemPropId.CreationTime, ref data);
                                fileInfo.CreationTime = NativeMethods.SafeCast(data, DateTime.Now);
                                _archive.GetProperty(i, ItemPropId.LastAccessTime, ref data);
                                fileInfo.LastAccessTime = NativeMethods.SafeCast(data, DateTime.Now);
                                _archive.GetProperty(i, ItemPropId.Size, ref data);
                                fileInfo.Size = NativeMethods.SafeCast<ulong>(data, 0);
                                if (fileInfo.Size == 0)
                                {
                                    fileInfo.Size = NativeMethods.SafeCast<uint>(data, 0);
                                }
                                _archive.GetProperty(i, ItemPropId.Attributes, ref data);
                                fileInfo.Attributes = NativeMethods.SafeCast<uint>(data, 0);
                                _archive.GetProperty(i, ItemPropId.IsDirectory, ref data);
                                fileInfo.IsDirectory = NativeMethods.SafeCast(data, false);
                                _archive.GetProperty(i, ItemPropId.Encrypted, ref data);
                                fileInfo.Encrypted = NativeMethods.SafeCast(data, false);
                                _archive.GetProperty(i, ItemPropId.Crc, ref data);
                                fileInfo.Crc = NativeMethods.SafeCast<uint>(data, 0);
                                _archive.GetProperty(i, ItemPropId.Comment, ref data);
                                fileInfo.Comment = NativeMethods.SafeCast(data, "")!;
                                _archive.GetProperty(i, ItemPropId.Method, ref data);
                                fileInfo.Method = NativeMethods.SafeCast(data, "")!;
                                _archiveFileData.Add(fileInfo);
                            }
                            catch (InvalidCastException)
                            {
                                ThrowException(null, new SharpSevenZipArchiveException("probably archive is corrupted."));
                            }
                        }

                        #endregion

                        #region Getting archive properties

                        var numProps = _archive.GetNumberOfArchiveProperties();
                        var archProps = new List<ArchiveProperty>((int)numProps);

                        for (uint i = 0; i < numProps; i++)
                        {
                            _archive.GetArchivePropertyInfo(i, out _, out var propId, out _);
                            _archive.GetArchiveProperty(propId, ref data);

                            if (propId == ItemPropId.Solid)
                            {
                                _isSolid = NativeMethods.SafeCast(data, true);
                            }

                            // TODO Add more archive properties
                            if (PropIdToName.PropIdNames.TryGetValue(propId, out string? name))
                            {
                                archProps.Add(new ArchiveProperty
                                {
                                    Name = name,
                                    Value = data.Object
                                });
                            }
                            else
                            {
                                Debug.WriteLine($"An unknown archive property encountered (code {((int)propId).ToString(CultureInfo.InvariantCulture)})");
                            }
                        }

                        _archiveProperties = new ReadOnlyCollection<ArchiveProperty>(archProps);

                        if (!_isSolid.HasValue && _format == InArchiveFormat.Zip)
                        {
                            _isSolid = false;
                        }

                        if (!_isSolid.HasValue)
                        {
                            _isSolid = true;
                        }

                        #endregion
                    }
                }
                catch (Exception)
                {
                    if (openCallback.ThrowException())
                    {
                        throw;
                    }
                }
            }

            if (disposeStream)
            {
                _archive.Close();
                _archiveStream = null;
            }

            _archiveFileInfoCollection = new ReadOnlyCollection<ArchiveFileInfo>(_archiveFileData);
        }
    }

    /// <summary>
    /// Reads what 7-Zip reports about the opened archive. None of these appear in a handler's
    /// enumerated archive-property list, so they can only be asked for by id.
    /// </summary>
    private void ReadDiagnostics()
    {
        var data = new PropVariant();

        _archive!.GetArchiveProperty(ItemPropId.ErrorFlags, ref data);
        _errorFlags = (ArchiveErrorFlags)NativeMethods.SafeCast<uint>(data, 0);
        _archive.GetArchiveProperty(ItemPropId.WarningFlags, ref data);
        _warningFlags = (ArchiveErrorFlags)NativeMethods.SafeCast<uint>(data, 0);
        _archive.GetArchiveProperty(ItemPropId.Error, ref data);
        _errorMessage = NativeMethods.SafeCast<string?>(data, null);
        _archive.GetArchiveProperty(ItemPropId.Warning, ref data);
        _warningMessage = NativeMethods.SafeCast<string?>(data, null);
        _archive.GetArchiveProperty(ItemPropId.PhysicalSize, ref data);
        var physicalSize = NumericProperty(data);
        _archive.GetArchiveProperty(ItemPropId.Offset, ref data);
        CheckArchiveBounds(physicalSize, NumericProperty(data));
    }

    /// <summary>
    /// Numeric archive properties arrive as VT_UI8, VT_UI4, VT_I8 or VT_I4 depending on the
    /// handler. A value above <see cref="long.MaxValue"/> cannot describe a readable stream
    /// and is reported as -1 so the caller discards it.
    /// </summary>
    private static long NumericProperty(PropVariant data)
    {
        object? value;

        try
        {
            value = data.Object;
        }
        catch (Exception)
        {
            return 0;
        }

        return value switch
        {
            ulong v => v <= long.MaxValue ? (long)v : -1,
            long v => v,
            uint v => v,
            int v => v,
            _ => 0
        };
    }

    /// <summary>
    /// Compares the archive's physical end against the stream, as CArc::ReadBasicProps does.
    /// Neither verdict is an archive property: for Zip, 7z and PE the handlers publish a
    /// physical size and leave the conclusion to the caller. Bytes past that end belong to no
    /// entry, and an end past the stream means the archive is short.
    /// </summary>
    private void CheckArchiveBounds(long physicalSize, long handlerOffset)
    {
        var total = _packedSize ?? (_fileName != null ? new FileInfo(_fileName).Length : -1);

        // 7-Zip splits the archive start the same way: the position the handler's stream was
        // opened at, plus the offset a kUseGlobalOffset handler reports for itself.
        var start = _offset + handlerOffset;

        if (physicalSize <= 0 || total < 0 || start < 0)
        {
            return;
        }

        var available = total - start;

        if (physicalSize < available)
        {
            if ((_errorFlags & ArchiveErrorFlags.DataAfterEnd) == 0)
            {
                _warningFlags |= ArchiveErrorFlags.DataAfterEnd;
            }
        }
        else if (physicalSize > available)
        {
            _errorFlags |= ArchiveErrorFlags.UnexpectedEnd;
        }
    }

    /// <summary>
    /// Ensure that _archiveFileData is loaded.
    /// </summary>
    /// <param name="disposeStream">Dispose the archive stream after this operation.</param>
    private void InitArchiveFileData(bool disposeStream)
    {
        if (_archiveFileData == null)
        {
            GetArchiveInfo(disposeStream);
        }
    }

    /// <summary>
    /// Produces an array of indexes from 0 to the maximum value in the specified array
    /// </summary>
    /// <param name="indexes">The source array</param>
    /// <returns>The array of indexes from 0 to the maximum value in the specified array</returns>
    private static uint[] SolidIndexes(uint[] indexes)
    {
        var max = indexes.Aggregate(0, (current, i) => Math.Max(current, (int)i));

        if (max > 0)
        {
            max++;
            var res = new uint[max];

            for (var i = 0; i < max; i++)
            {
                res[i] = (uint)i;
            }

            return res;
        }

        return indexes;
    }

    /// <summary>
    /// Checks whether all the indexes are valid.
    /// </summary>
    /// <param name="indexes">The indexes to check.</param>
    /// <returns>True is valid; otherwise, false.</returns>
    private static bool CheckIndexes(params int[] indexes)
    {
        return indexes.All(i => i >= 0);
    }

    private void ArchiveExtractCallbackCommonInit(ArchiveExtractCallback aec)
    {
        aec.Open += OpenEventProxy;
        aec.FileExtractionStarted += FileExtractionStartedEventProxy;
        aec.FileExtractionFinished += FileExtractionFinishedEventProxy;
        aec.Extracting += ExtractingEventProxy;
        aec.FileExists += FileExistsEventProxy;
    }

    /// <summary>
    /// Gets the IArchiveExtractCallback callback
    /// </summary>
    /// <param name="directory">The directory where extract the files</param>
    /// <param name="filesCount">The number of files to be extracted</param>
    /// <param name="actualIndexes">The list of actual indexes (solid archives support)</param>
    /// <returns>The ArchiveExtractCallback callback</returns>
    private ArchiveExtractCallback GetArchiveExtractCallback(string directory, int filesCount, List<uint>? actualIndexes)
    {
        var aec = string.IsNullOrEmpty(Password) ?
            new ArchiveExtractCallback(_archive!, directory, filesCount, PreserveDirectoryStructure, actualIndexes, this) :
            new ArchiveExtractCallback(_archive!, directory, filesCount, PreserveDirectoryStructure, actualIndexes, Password, this);
        ArchiveExtractCallbackCommonInit(aec);

        return aec;
    }

    /// <summary>
    /// Gets the IArchiveExtractCallback callback
    /// </summary>
    /// <param name="stream">The stream where extract the file</param>
    /// <param name="index">The file index</param>
    /// <param name="filesCount">The number of files to be extracted</param>
    /// <returns>The ArchiveExtractCallback callback</returns>
    private ArchiveExtractCallback GetArchiveExtractCallback(Stream stream, uint index, int filesCount)
    {
        var aec = string.IsNullOrEmpty(Password)
                  ? new ArchiveExtractCallback(_archive!, stream, filesCount, index, this)
                  : new ArchiveExtractCallback(_archive!, stream, filesCount, index, Password, this);
        ArchiveExtractCallbackCommonInit(aec);

        return aec;
    }

    private void FreeArchiveExtractCallback(ArchiveExtractCallback callback)
    {
        HasDataAfterEnd |= callback.HasDataAfterEnd;

        // gz, bz2, xz and zstd publish no physical size before decoding and only learn about
        // trailing or missing data while it runs, so what was read at open time is stale.
        if (_archive != null)
        {
            try
            {
                ReadDiagnostics();
            }
            catch (Exception)
            {
                // Keep what the open reported.
            }
        }

        callback.Open -= OpenEventProxy;
        callback.FileExtractionStarted -= FileExtractionStartedEventProxy;
        callback.FileExtractionFinished -= FileExtractionFinishedEventProxy;
        callback.Extracting -= ExtractingEventProxy;
        callback.FileExists -= FileExistsEventProxy;
    }

    #endregion

    /// <summary>
    /// Checks if the specified stream supports extraction.
    /// </summary>
    /// <param name="stream">The stream to check.</param>
    private static void ValidateStream(Stream stream)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(stream);
#else
        if (stream == null)
        {
            throw new ArgumentNullException(nameof(stream));
        }
#endif

        if (!stream.CanSeek || !stream.CanRead)
        {
            throw new ArgumentException("The specified stream can not seek or read.", nameof(stream));
        }

        if (stream.Length == 0)
        {
            throw new ArgumentException("The specified stream has zero length.", nameof(stream));
        }
    }

    #region IDisposable Members

    private void CommonDispose()
    {
        if (_opened)
        {
            try
            {
                _archive?.Close();
            }
            catch (Exception) { }
            _opened = false;
        }

        _archive = null;
        _archiveFileData = null;
        _archiveProperties = null;
        _archiveFileInfoCollection = null;

        if (_inStream != null && !_leaveOpen)
        {
            _inStream.Dispose();
            _inStream = null;
        }

        if (_openCallback != null)
        {
            try
            {
                _openCallback.Dispose();
            }
            catch (ObjectDisposedException) { }
            _openCallback = null;
        }

        if (_archiveStream != null && !_leaveOpen)
        {
            if (_archiveStream is IDisposable disposable)
            {
                try
                {
                    if (disposable is DisposeVariableWrapper wrapper)
                    {
                        wrapper.DisposeStream = true;
                    }

                    disposable.Dispose();
                }
                catch (ObjectDisposedException) { }
                _archiveStream = null;
            }
        }

        SharpSevenZipLibraryManager.FreeLibrary(this, _format);
    }

    /// <summary>
    /// Releases the unmanaged resources used by SharpSevenZipExtractor.
    /// </summary>
    public void Dispose()
    {
        if (_asynchronousDisposeLock)
        {
            // ExtractionFinished fires inside the task body before ReleaseContext() clears
            // the lock, so a caller that disposes immediately after the event may arrive
            // here while the lock is still held.  Spin-wait rather than throw: Dispose()
            // must not throw per IDisposable contract.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_asynchronousDisposeLock && sw.ElapsedMilliseconds < 10_000)
                Thread.Sleep(5);
        }

        if (!_disposed)
        {
            CommonDispose();
        }

        _disposed = true;
    }

    #endregion

    #region Core public Members

    #region Events

    /// <summary>
    /// Occurs when a new file is going to be unpacked.
    /// </summary>
    /// <remarks>Occurs when 7-zip engine requests for an output stream for a new file to unpack in.</remarks>
    public event EventHandler<FileInfoEventArgs>? FileExtractionStarted;

    /// <summary>
    /// Occurs when a file has been successfully unpacked.
    /// </summary>
    public event EventHandler<FileInfoEventArgs>? FileExtractionFinished;

    /// <summary>
    /// Occurs when the archive has been unpacked.
    /// </summary>
    public event EventHandler<EventArgs>? ExtractionFinished;

    /// <summary>
    /// Occurs when data are being extracted.
    /// </summary>
    /// <remarks>Use this event for accurate progress handling and various ProgressBar.StepBy(e.PercentDelta) routines.</remarks>
    public event EventHandler<ProgressEventArgs>? Extracting;

    /// <summary>
    /// Occurs during the extraction when a file already exists.
    /// </summary>
    public event EventHandler<FileOverwriteEventArgs>? FileExists;

    #region Event proxies

    /// <summary>
    /// Event proxy for Open
    /// </summary>
    /// <param name="sender">The sender of the event.</param>
    /// <param name="e">The event arguments.</param>
    private void OpenEventProxy(object? sender, OpenEventArgs e)
    {
        _unpackedSize = (long)e.TotalSize;
    }

    /// <summary>
    /// Event proxy for FileExtractionStarted.
    /// </summary>
    /// <param name="sender">The sender of the event.</param>
    /// <param name="e">The event arguments.</param>
    private void FileExtractionStartedEventProxy(object? sender, FileInfoEventArgs e)
    {
        OnEvent(FileExtractionStarted, e, true);
    }

    /// <summary>
    /// Event proxy for FileExtractionFinished.
    /// </summary>
    /// <param name="sender">The sender of the event.</param>
    /// <param name="e">The event arguments.</param>
    private void FileExtractionFinishedEventProxy(object? sender, FileInfoEventArgs e)
    {
        OnEvent(FileExtractionFinished, e, true);
    }

    /// <summary>
    /// Event proxy for Extracting.
    /// </summary>
    /// <param name="sender">The sender of the event.</param>
    /// <param name="e">The event arguments.</param>
    private void ExtractingEventProxy(object? sender, ProgressEventArgs e)
    {
        OnEvent(Extracting, e, false);
    }

    /// <summary>
    /// Event proxy for FileExists.
    /// </summary>
    /// <param name="sender">The sender of the event.</param>
    /// <param name="e">The event arguments.</param>
    private void FileExistsEventProxy(object? sender, FileOverwriteEventArgs e)
    {
        OnEvent(FileExists, e, true);
    }

    #endregion

    #endregion

    #region Properties

    /// <summary>
    /// Gets the collection of ArchiveFileInfo with all information about files in the archive
    /// </summary>
    public ReadOnlyCollection<ArchiveFileInfo> ArchiveFileData
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _archiveFileInfoCollection!;
        }
    }

    /// <summary>
    /// Gets the properties for the current archive
    /// </summary>
    public ReadOnlyCollection<ArchiveProperty> ArchiveProperties
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _archiveProperties!;
        }
    }

    /// <summary>
    /// Gets the problems 7-Zip reported for the archive. Anything other than
    /// <see cref="ArchiveErrorFlags.None"/> means the archive cannot be extracted in full,
    /// even when extraction itself reports no failure.
    /// <see cref="ArchiveErrorFlags.UnexpectedEnd"/> is also raised when the physical size
    /// runs past the stream, which is where 7-Zip's own tools derive it from.
    /// </summary>
    public ArchiveErrorFlags ErrorFlags
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _errorFlags;
        }
    }

    /// <summary>
    /// Gets the non-fatal problems 7-Zip reported for the archive.
    /// <see cref="ArchiveErrorFlags.DataAfterEnd"/> is measured against the physical size
    /// rather than taken from a handler, which is where 7-Zip's own tools get it from.
    /// </summary>
    public ArchiveErrorFlags WarningFlags
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _warningFlags;
        }
    }

    /// <summary>
    /// Gets the error message the format handler supplied, if any.
    /// </summary>
    public string? ErrorMessage
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _errorMessage;
        }
    }

    /// <summary>
    /// Gets the warning message the format handler supplied, if any.
    /// </summary>
    public string? WarningMessage
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _warningMessage;
        }
    }

    /// <summary>
    /// Gets the collection of all file names contained in the archive.
    /// </summary>
    /// <remarks>
    /// Each get recreates the collection
    /// </remarks>
    public ReadOnlyCollection<string> ArchiveFileNames
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);
            var fileNames = new List<string>(_archiveFileData!.Count);

            fileNames.AddRange(_archiveFileData.Select(afi => afi.FileName));

            return new ReadOnlyCollection<string>(fileNames);
        }
    }

    /// <summary>
    /// Gets the list of archive volume file names.
    /// </summary>
    public ReadOnlyCollection<string> VolumeFileNames
    {
        get
        {
            DisposedCheck();
            InitArchiveFileData(true);

            return _volumeFileNames!;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the archive declared more packed data than the
    /// decoder consumed. The extracted content itself passed its CRC check.
    /// </summary>
    public bool HasDataAfterEnd { get; private set; }
    #endregion

    /// <summary>
    /// Performs the archive integrity test.
    /// </summary>
    /// <returns>True is the archive is ok; otherwise, false.</returns>
    public bool Check()
    {
        DisposedCheck();

        try
        {
            InitArchiveFileData(false);
            var archiveStream = GetArchiveStream(true);
            var openCallback = GetArchiveOpenCallback();

            if (!OpenArchive(archiveStream, openCallback))
            {
                return false;
            }

            using var aec = GetArchiveExtractCallback("", (int)_filesCount!, null);

            try
            {
                CheckedExecute(
                    _archive!.Extract(null, uint.MaxValue, 1, aec),
                    SharpSevenZipExtractionFailedException.DEFAULT_MESSAGE, aec);
            }
            finally
            {
                FreeArchiveExtractCallback(aec);
            }

            // Extraction tolerates trailing data, but 7-Zip's own test command counts it as
            // a file error, so the integrity check stays as strict as it was.
            if (aec.HasDataAfterEnd)
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _archive?.Close();

            if (_archiveStream is IDisposable disposable)
            {
                // A failure before GetArchiveStream(true) leaves the wrapper set to keep its
                // base stream open. Since the reference is dropped right below, disposing it
                // half-way would strand the archive's file handle until finalization.
                if (disposable is DisposeVariableWrapper wrapper)
                {
                    wrapper.DisposeStream = true;
                }

                disposable.Dispose();
            }

            _archiveStream = null;
            _opened = false;
        }

        return true;
    }

    /// <summary>
    /// Unpacks the file by its index to the specified stream.
    /// </summary>
    /// <param name="index">Index in the archive file table.</param>
    /// <returns>The stream where the file is to be unpacked.</returns>
    public Stream OpenFileStream(int index)
    {
        var stream = new ExtractStream();

        ThreadPool.QueueUserWorkItem(state =>
        {
            ExtractFile(index, stream);
        });

        return stream;
    }

    #region ExtractFile overloads

    /// <summary>
    /// Unpacks the file by its name to the specified stream.
    /// </summary>
    /// <param name="fileName">The file full name in the archive file table.</param>
    /// <param name="stream">The stream where the file is to be unpacked.</param>
    public void ExtractFile(string fileName, Stream stream)
    {
        DisposedCheck();

        InitArchiveFileData(false);
        var index = -1;

        foreach (var afi in _archiveFileData!)
        {
            if (afi.FileName == fileName && !afi.IsDirectory)
            {
                index = afi.Index;
                break;
            }
        }

        if (index == -1)
        {
            if (!ThrowException(null, new ArgumentOutOfRangeException(
                                          nameof(fileName),
                                          "The specified file name was not found in the archive file table.")))
            {
                return;
            }
        }
        else
        {
            ExtractFile(index, stream);
        }
    }

    /// <summary>
    /// Unpacks the file by its index to the specified stream.
    /// </summary>
    /// <param name="index">Index in the archive file table.</param>
    /// <param name="stream">The stream where the file is to be unpacked.</param>
    public void ExtractFile(int index, Stream stream)
    {
        DisposedCheck();
        ClearExceptions();

        if (!CheckIndexes(index))
        {
            if (!ThrowException(null, new ArgumentException("The index must be more or equal to zero.", nameof(index))))
            {
                return;
            }
        }

        if (!stream.CanWrite)
        {
            if (!ThrowException(null, new ArgumentException("The specified stream can not be written.", nameof(stream))))
            {
                return;
            }
        }

        InitArchiveFileData(false);

        if (index > _filesCount - 1)
        {
            if (!ThrowException(null, new ArgumentOutOfRangeException(
                                          nameof(index), "The specified index is greater than the archive files count.")))
            {
                return;
            }
        }

        var archiveStream = GetArchiveStream(false);
        var openCallback = GetArchiveOpenCallback();

        if (!OpenArchive(archiveStream, openCallback))
        {
            return;
        }

        try
        {
            var indexes = new[] { (uint)index };
            var entry = _archiveFileData![index];

            if (_isSolid!.Value && !entry.Method.Equals("Copy", StringComparison.InvariantCultureIgnoreCase))
            {
                indexes = SolidIndexes(indexes);
            }

            using var aec = GetArchiveExtractCallback(stream, (uint)index, indexes.Length);

            try
            {
                CheckedExecute(
                    _archive!.Extract(indexes, (uint)indexes.Length, 0, aec),
                    SharpSevenZipExtractionFailedException.DEFAULT_MESSAGE, aec);
                (stream as ExtractStream)?.SignalEndOfStream();
            }
            finally
            {
                FreeArchiveExtractCallback(aec);
            }
        }
        catch (Exception)
        {
            if (openCallback.ThrowException())
            {
                throw;
            }
        }

        OnEvent(ExtractionFinished, EventArgs.Empty, false);
        ThrowUserException();
    }

    #endregion

    #region ExtractFiles overloads

    /// <summary>
    /// Unpacks files by their indices to the specified directory.
    /// </summary>
    /// <param name="indexes">indexes of the files in the archive file table.</param>
    /// <param name="directory">Directory where the files are to be unpacked.</param>
    public void ExtractFiles(string directory, params int[] indexes)
    {
        DisposedCheck();
        ClearExceptions();

        if (!CheckIndexes(indexes))
        {
            if (!ThrowException(null, new ArgumentException("The indexes must be more or equal to zero.", nameof(indexes))))
            {
                return;
            }
        }

        InitArchiveFileData(false);

        #region Indexes stuff

        var uIndexes = new uint[indexes.Length];

        for (var i = 0; i < indexes.Length; i++)
        {
            uIndexes[i] = (uint)indexes[i];
        }

        if (uIndexes.Where(i => i >= _filesCount).Any(
            i => !ThrowException(null,
                                 new ArgumentOutOfRangeException(nameof(indexes),
                                                                $"Index must be less than {_filesCount!.Value.ToString(CultureInfo.InvariantCulture)}!"))))
        {
            return;
        }

        var origIndexes = new List<uint>(uIndexes);
        origIndexes.Sort();
        uIndexes = origIndexes.ToArray();

        if (_isSolid!.Value)
        {
            uIndexes = SolidIndexes(uIndexes);
        }

        #endregion

        try
        {
            IInStream archiveStream;

            using ((archiveStream = GetArchiveStream(origIndexes.Count != 1)) as IDisposable)
            {
                var openCallback = GetArchiveOpenCallback();

                if (!OpenArchive(archiveStream, openCallback))
                {
                    return;
                }

                try
                {
                    using var aec = GetArchiveExtractCallback(directory, (int)_filesCount!, origIndexes);

                    try
                    {
                        CheckedExecute(
                            _archive!.Extract(uIndexes, (uint)uIndexes.Length, 0, aec),
                            SharpSevenZipExtractionFailedException.DEFAULT_MESSAGE, aec);
                    }
                    finally
                    {
                        FreeArchiveExtractCallback(aec);
                    }
                }
                catch (Exception)
                {
                    if (openCallback.ThrowException())
                    {
                        throw;
                    }
                }
            }

            OnEvent(ExtractionFinished, EventArgs.Empty, false);
        }
        finally
        {
            if (origIndexes.Count > 1)
            {
                _archive?.Close();
                _archiveStream = null;
                _opened = false;
            }
        }

        ThrowUserException();
    }

    /// <summary>
    /// Unpacks files by their full names to the specified directory.
    /// </summary>
    /// <param name="fileNames">Full file names in the archive file table.</param>
    /// <param name="directory">Directory where the files are to be unpacked.</param>
    public void ExtractFiles(string directory, params string[] fileNames)
    {
        DisposedCheck();
        InitArchiveFileData(false);
        var indexes = new List<int>(fileNames.Length);
        var archiveFileNames = new List<string>(ArchiveFileNames);

        foreach (var fn in fileNames)
        {
            if (!archiveFileNames.Contains(fn))
            {
                if (!ThrowException(null, new ArgumentOutOfRangeException(nameof(fileNames), $"File \"{fn}\" was not found in the archive file table.")))
                {
                    return;
                }
            }
            else
            {
                foreach (var afi in _archiveFileData!)
                {
                    if (afi.FileName == fn && !afi.IsDirectory)
                    {
                        indexes.Add(afi.Index);
                        break;
                    }
                }
            }
        }

        ExtractFiles(directory, indexes.ToArray());
    }

    /// <summary>
    /// Extracts files from the archive, giving a callback the choice what
    /// to do with each file. The order of the files is given by the archive.
    /// 7-Zip (and any other solid) archives are NOT supported.
    /// </summary>
    /// <param name="extractFileCallback">The callback to call for each file in the archive.</param>
    /// <exception cref="SharpSevenZipExtractionFailedException">Thrown when trying to extract from solid archives.</exception>
    public void ExtractFiles(ExtractFileCallback extractFileCallback)
    {
        DisposedCheck();
        InitArchiveFileData(false);

        if (IsSolid)
        {
            throw new SharpSevenZipExtractionFailedException("Solid archives are not supported.");
        }

        foreach (var archiveFileInfo in ArchiveFileData)
        {
            var extractFileCallbackArgs = new ExtractFileCallbackArgs(archiveFileInfo);
            extractFileCallback(extractFileCallbackArgs);

            if (extractFileCallbackArgs.CancelExtraction)
            {
                break;
            }

            if (extractFileCallbackArgs.ExtractToStream != null || extractFileCallbackArgs.ExtractToFile != null)
            {
                var callDone = false;

                try
                {
                    if (extractFileCallbackArgs.ExtractToStream != null)
                    {
                        ExtractFile(archiveFileInfo.Index, extractFileCallbackArgs.ExtractToStream);
                    }
                    else
                    {
                        using var file = new FileStream(extractFileCallbackArgs.ExtractToFile!, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192);
                        ExtractFile(archiveFileInfo.Index, file);
                    }

                    callDone = true;
                }
                catch (Exception ex)
                {
                    extractFileCallbackArgs.Exception = ex;
                    extractFileCallbackArgs.Reason = ExtractFileCallbackReason.Failure;
                    extractFileCallback(extractFileCallbackArgs);

                    if (!ThrowException(null, ex))
                    {
                        return;
                    }
                }

                if (callDone)
                {
                    extractFileCallbackArgs.Reason = ExtractFileCallbackReason.Done;
                    extractFileCallback(extractFileCallbackArgs);
                }
            }
        }
    }

    #endregion

    /// <summary>
    /// Unpacks the whole archive to the specified directory.
    /// </summary>
    /// <param name="directory">The directory where the files are to be unpacked.</param>
    public void ExtractArchive(string directory)
    {
        DisposedCheck();
        ClearExceptions();
        InitArchiveFileData(false);

        try
        {
            IInStream archiveStream;

            using ((archiveStream = GetArchiveStream(true)) as IDisposable)
            {
                var openCallback = GetArchiveOpenCallback();

                if (!OpenArchive(archiveStream, openCallback))
                {
                    return;
                }

                try
                {
                    using var aec = GetArchiveExtractCallback(directory, (int)_filesCount!, null);

                    try
                    {
                        CheckedExecute(
                            _archive!.Extract(null, uint.MaxValue, 0, aec),
                            SharpSevenZipExtractionFailedException.DEFAULT_MESSAGE, aec);
                        OnEvent(ExtractionFinished, EventArgs.Empty, false);
                    }
                    finally
                    {
                        FreeArchiveExtractCallback(aec);
                    }
                }
                catch (Exception)
                {
                    if (openCallback.ThrowException())
                    {
                        throw;
                    }
                }
            }
        }
        finally
        {
            _archive?.Close();
            _archiveStream = null;
            _opened = false;
        }

        ThrowUserException();
    }

    #endregion

    #region LZMA SDK functions

    internal static byte[] GetLzmaProperties(Stream inStream, out long outSize)
    {
        var lzmAproperties = new byte[5];

        if (inStream.Read(lzmAproperties, 0, 5) != 5)
        {
            throw new LzmaException();
        }

        outSize = 0;

        for (var i = 0; i < 8; i++)
        {
            var b = inStream.ReadByte();

            if (b < 0)
            {
                throw new LzmaException();
            }

            outSize |= ((long)(byte)b) << (i << 3);
        }

        return lzmAproperties;
    }

    /// <summary>
    /// Decompress the specified stream (C# inside)
    /// </summary>
    /// <param name="inStream">The source compressed stream</param>
    /// <param name="outStream">The destination uncompressed stream</param>
    /// <param name="inLength">The length of compressed data (null for inStream.Length)</param>
    /// <param name="codeProgressEvent">The event for handling the code progress</param>
    public static void DecompressStream(Stream inStream, Stream outStream, int? inLength, EventHandler<ProgressEventArgs> codeProgressEvent)
    {
        if (!inStream.CanRead || !outStream.CanWrite)
        {
            throw new ArgumentException("The specified streams are invalid.");
        }

        var decoder = new Decoder();
        var inSize = (inLength ?? inStream.Length) - inStream.Position;
        decoder.SetDecoderProperties(GetLzmaProperties(inStream, out var outSize));
        decoder.Code(inStream, outStream, inSize, outSize, new LzmaProgressCallback(inSize, codeProgressEvent));
    }

    /// <summary>
    /// Decompress byte array compressed with LZMA algorithm (C# inside)
    /// </summary>
    /// <param name="data">Byte array to decompress</param>
    /// <returns>Decompressed byte array</returns>
    public static byte[] ExtractBytes(byte[] data)
    {
        using var inStream = new MemoryStream(data);

        var decoder = new Decoder();
        inStream.Seek(0, 0);

        using var outStream = new MemoryStream();

        decoder.SetDecoderProperties(GetLzmaProperties(inStream, out var outSize));
        decoder.Code(inStream, outStream, inStream.Length - inStream.Position, outSize, null);
        return outStream.ToArray();
    }

    #endregion
}
