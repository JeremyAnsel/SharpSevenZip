using SharpSevenZip.Exceptions;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.InteropServices.Marshalling;
#endif
using System.Text;

namespace SharpSevenZip;

/// <summary>
/// 7-zip library low-level wrapper.
/// </summary>
internal static class SharpSevenZipLibraryManager
{
    /// <summary>
    /// Synchronization root for all locking.
    /// </summary>
    private static readonly object SyncRoot = new();

    /// <summary>
    /// Path to the 7-zip dll.
    /// </summary>
    /// <remarks>7zxa.dll supports only decoding from .7z archives.
    /// Features of 7za.dll: 
    ///     - Supporting 7z format;
    ///     - Built encoders: LZMA, PPMD, BCJ, BCJ2, COPY, AES-256 Encryption.
    ///     - Built decoders: LZMA, PPMD, BCJ, BCJ2, COPY, AES-256 Encryption, BZip2, Deflate.
    /// 7z.dll (from the 7-zip distribution) supports every InArchiveFormat for encoding and decoding.
    /// </remarks>
    private static string? _libraryFileName;

    private static string? DetermineLibraryFilePath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string location = AppContext.BaseDirectory;

            if (string.IsNullOrEmpty(location))
            {
                return null;
            }

            return Path.Combine(location, GetArchitectureDirectory(RuntimeInformation.ProcessArchitecture), "7z.dll");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return "/usr/lib/7zip/7z.so";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "/usr/local/lib/lib7z.dylib";
        }
        else
        {
            throw new PlatformNotSupportedException("Unsupported platform.");
        }
    }

    internal static string GetArchitectureDirectory(Architecture processArchitecture)
    {
        return processArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            _ => Environment.Is64BitProcess ? "x64" : "x86"
        };
    }

    /// <summary>
    /// 7-zip library handle.
    /// </summary>
    private static IntPtr _modulePtr;

    /// <summary>
    /// 7-zip library features.
    /// </summary>
    private static LibraryFeature? _features;

    private static Dictionary<object, Dictionary<InArchiveFormat, IInArchive?>>? _inArchives;
    private static Dictionary<object, Dictionary<OutArchiveFormat, IOutArchive?>>? _outArchives;
    private static int _totalUsers;
    private static bool? _modifyCapable;

#if NET8_0_OR_GREATER

    private static readonly ComWrappers _comWrappers;

    static SharpSevenZipLibraryManager()
    {
        _comWrappers = new StrategyBasedComWrappers();
    }

#endif

    private static void InitUserInFormat(object user, InArchiveFormat format)
    {
        if (!_inArchives!.TryGetValue(user, out Dictionary<InArchiveFormat, IInArchive?>? value))
        {
            value = new Dictionary<InArchiveFormat, IInArchive?>();
            _inArchives.Add(user, value);
        }

        if (!value.ContainsKey(format))
        {
            value.Add(format, null);
            _totalUsers++;
        }
    }

    private static void InitUserOutFormat(object user, OutArchiveFormat format)
    {
        if (!_outArchives!.TryGetValue(user, out Dictionary<OutArchiveFormat, IOutArchive?>? value))
        {
            value = new Dictionary<OutArchiveFormat, IOutArchive?>();
            _outArchives.Add(user, value);
        }

        if (!value.ContainsKey(format))
        {
            value.Add(format, null);
            _totalUsers++;
        }
    }

    private static void Init()
    {
        _inArchives = new Dictionary<object, Dictionary<InArchiveFormat, IInArchive?>>();
        _outArchives = new Dictionary<object, Dictionary<OutArchiveFormat, IOutArchive?>>();
    }

    /// <summary>
    /// Loads the 7-zip library if necessary and adds user to the reference list
    /// </summary>
    /// <param name="user">Caller of the function</param>
    /// <param name="format">Archive format</param>
    public static void LoadLibrary(object user, Enum format)
    {
        lock (SyncRoot)
        {
            if (_inArchives == null || _outArchives == null)
            {
                Init();
            }

            if (_modulePtr == IntPtr.Zero)
            {
                _libraryFileName ??= DetermineLibraryFilePath();

                if (!File.Exists(_libraryFileName))
                {
                    throw new SharpSevenZipLibraryException("DLL file does not exist.");
                }

                if ((_modulePtr = NativeMethods.LoadLibrary(_libraryFileName!)) == IntPtr.Zero)
                {
                    throw new SharpSevenZipLibraryException($"failed to load library from \"{_libraryFileName}\".");
                }

                if (NativeMethods.GetProcAddress(_modulePtr, "GetHandlerProperty") == IntPtr.Zero)
                {
                    NativeMethods.FreeLibrary(_modulePtr);
                    throw new SharpSevenZipLibraryException("library is invalid.");
                }
            }

            if (format is InArchiveFormat archiveFormat)
            {
                InitUserInFormat(user, archiveFormat);
                return;
            }

            if (format is OutArchiveFormat outArchiveFormat)
            {
                InitUserOutFormat(user, outArchiveFormat);
                return;
            }

            throw new ArgumentException($"Enum {format} is not a valid archive format attribute!");
        }
    }

    /// <summary>
    /// Gets the value indicating whether the library supports modifying archives.
    /// </summary>
    public static bool ModifyCapable
    {
        get
        {
            lock (SyncRoot)
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    _modifyCapable = true;
                }

                if (!_modifyCapable.HasValue)
                {
                    _libraryFileName ??= DetermineLibraryFilePath();

                    var dllVersionInfo = FileVersionInfo.GetVersionInfo(_libraryFileName!);
                    _modifyCapable = dllVersionInfo.FileMajorPart >= 9;
                }

                return _modifyCapable.Value;
            }
        }
    }

    static readonly string Namespace = Assembly.GetExecutingAssembly().GetManifestResourceNames()[0].Split('.')[0];

    private static string GetResourceString(string str)
    {
        return $"{Namespace}.arch.{str}";
    }

    private static bool ExtractionBenchmark(string archiveFileName, Stream outStream, ref LibraryFeature? features, LibraryFeature testedFeature)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(GetResourceString(archiveFileName));

        try
        {
            using var extractor = new SharpSevenZipExtractor(stream!);
            extractor.ExtractFile(0, outStream);
        }
        catch (Exception)
        {
            return false;
        }

        features |= testedFeature;
        return true;
    }

    private static bool CompressionBenchmark(Stream inStream, Stream outStream, OutArchiveFormat format, CompressionMethod method, ref LibraryFeature? features, LibraryFeature testedFeature)
    {
        try
        {
            var compressor = new SharpSevenZipCompressor
            {
                ArchiveFormat = format,
                CompressionMethod = method
            };

            compressor.CompressStream(inStream, outStream);
        }
        catch (Exception)
        {
            return false;
        }

        features |= testedFeature;
        return true;
    }

    public static LibraryFeature CurrentLibraryFeatures
    {
        get
        {
            lock (SyncRoot)
            {
                if (_features.HasValue)
                {
                    return _features.Value;
                }

                _features = LibraryFeature.None;

                #region Benchmark

                #region Extraction features

                using (var outStream = new MemoryStream())
                {
                    ExtractionBenchmark("Test.lzma.7z", outStream, ref _features, LibraryFeature.Extract7z);
                    ExtractionBenchmark("Test.lzma2.7z", outStream, ref _features, LibraryFeature.Extract7zLZMA2);

                    var i = 0;

                    if (ExtractionBenchmark("Test.bzip2.7z", outStream, ref _features, _features!.Value))
                    {
                        i++;
                    }

                    if (ExtractionBenchmark("Test.ppmd.7z", outStream, ref _features, _features!.Value))
                    {
                        i++;
                        if (i == 2 && (_features & LibraryFeature.Extract7z) != 0 &&
                            (_features & LibraryFeature.Extract7zLZMA2) != 0)
                        {
                            _features |= LibraryFeature.Extract7zAll;
                        }
                    }

                    ExtractionBenchmark("Test.rar", outStream, ref _features, LibraryFeature.ExtractRar);
                    ExtractionBenchmark("Test.tar", outStream, ref _features, LibraryFeature.ExtractTar);
                    ExtractionBenchmark("Test.txt.bz2", outStream, ref _features, LibraryFeature.ExtractBzip2);
                    ExtractionBenchmark("Test.txt.gz", outStream, ref _features, LibraryFeature.ExtractGzip);
                    ExtractionBenchmark("Test.txt.xz", outStream, ref _features, LibraryFeature.ExtractXz);
                    ExtractionBenchmark("Test.zip", outStream, ref _features, LibraryFeature.ExtractZip);
                }

                #endregion

                #region Compression features

                using (var inStream = new MemoryStream())
                {
                    inStream.Write(Encoding.UTF8.GetBytes("Test"), 0, 4);

                    using var outStream = new MemoryStream();

                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.SevenZip, CompressionMethod.Default,
                        ref _features, LibraryFeature.Compress7z);
                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.SevenZip, CompressionMethod.Lzma2,
                        ref _features, LibraryFeature.Compress7zLZMA2);

                    var i = 0;

                    if (_features != null && CompressionBenchmark(inStream, outStream,
                            OutArchiveFormat.SevenZip, CompressionMethod.BZip2,
                            ref _features, _features.Value))
                    {
                        i++;
                    }

                    if (_features != null && CompressionBenchmark(inStream, outStream,
                            OutArchiveFormat.SevenZip, CompressionMethod.Ppmd,
                            ref _features, _features.Value))
                    {
                        i++;
                        if (i == 2 && (_features & LibraryFeature.Compress7z) != 0 &&
                        (_features & LibraryFeature.Compress7zLZMA2) != 0)
                        {
                            _features |= LibraryFeature.Compress7zAll;
                        }
                    }

                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.Zip, CompressionMethod.Default,
                        ref _features, LibraryFeature.CompressZip);
                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.BZip2, CompressionMethod.Default,
                        ref _features, LibraryFeature.CompressBzip2);
                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.GZip, CompressionMethod.Default,
                        ref _features, LibraryFeature.CompressGzip);
                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.Tar, CompressionMethod.Default,
                        ref _features, LibraryFeature.CompressTar);
                    CompressionBenchmark(inStream, outStream,
                        OutArchiveFormat.XZ, CompressionMethod.Default,
                        ref _features, LibraryFeature.CompressXz);
                }

                #endregion

                #endregion

                if (_features != null && ModifyCapable && (_features.Value & LibraryFeature.Compress7z) != 0)
                {
                    _features |= LibraryFeature.Modify;
                }

                return _features!.Value;
            }
        }
    }

    /// <summary>
    /// Removes user from reference list and frees the 7-zip library if it becomes empty
    /// </summary>
    /// <param name="user">Caller of the function</param>
    /// <param name="format">Archive format</param>
    public static void FreeLibrary(object user, Enum format)
    {
        lock (SyncRoot)
        {
            if (_modulePtr != IntPtr.Zero)
            {
                if (format is InArchiveFormat archiveFormat)
                {
                    if (_inArchives != null && _inArchives.TryGetValue(user, out Dictionary<InArchiveFormat, IInArchive?>? userValue) &&
                        userValue.TryGetValue(archiveFormat, out IInArchive? formatValue) &&
                        formatValue != null)
                    {
#if !NET8_0_OR_GREATER
                        try
                        {
                            Marshal.ReleaseComObject(formatValue);
                        }
                        catch (InvalidComObjectException) { }
#endif
                        userValue.Remove(archiveFormat);
                        _totalUsers--;

                        if (userValue.Count == 0)
                        {
                            _inArchives.Remove(user);
                        }
                    }
                }
                else if (format is OutArchiveFormat outArchiveFormat)
                {
                    if (_outArchives != null && _outArchives.TryGetValue(user, out Dictionary<OutArchiveFormat, IOutArchive?>? userValue) &&
                        userValue.TryGetValue(outArchiveFormat, out IOutArchive? formatValue) &&
                        formatValue != null)
                    {
#if !NET8_0_OR_GREATER
                        try
                        {
                            Marshal.ReleaseComObject(formatValue);
                        }
                        catch (InvalidComObjectException) { }
#endif
                        userValue.Remove(outArchiveFormat);
                        _totalUsers--;

                        if (userValue.Count == 0)
                        {
                            _outArchives.Remove(user);
                        }
                    }
                }

                if ((_inArchives == null || _inArchives.Count == 0) && (_outArchives == null || _outArchives.Count == 0))
                {
                    _inArchives = null;
                    _outArchives = null;
                }
            }
        }
    }

    public static void FreeModuleLibrary()
    {
        lock (SyncRoot)
        {
            if (_modulePtr != IntPtr.Zero)
            {
                NativeMethods.FreeLibrary(_modulePtr);
                _modulePtr = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Gets IInArchive interface to extract 7-zip archives.
    /// </summary>
    /// <param name="format">Archive format.</param>
    /// <param name="user">Archive format user.</param>
    public unsafe static IInArchive InArchive(InArchiveFormat format, object user)
    {
        lock (SyncRoot)
        {
            if (!_inArchives!.TryGetValue(user, out Dictionary<InArchiveFormat, IInArchive?>? archives)
                || !archives.TryGetValue(format, out IInArchive? existingArchive)
                || existingArchive == null)
            {
                if (_modulePtr == IntPtr.Zero)
                {
                    LoadLibrary(user, format);

                    if (_modulePtr == IntPtr.Zero)
                    {
                        throw new SharpSevenZipLibraryException();
                    }
                }

#if NET8_0_OR_GREATER
                var createObject = (delegate*<ref Guid, ref Guid, out nint, int>)
                        NativeMethods.GetProcAddress(_modulePtr, "CreateObject");

                var interfaceId = typeof(IInArchive).GUID;
                var classId = Formats.InFormatGuids[format];

                IInArchive result;
                try
                {
                    createObject(ref classId, ref interfaceId, out nint resultPtr);
                    result = (IInArchive)_comWrappers.GetOrCreateObjectForComInstance(resultPtr, CreateObjectFlags.None);

                    _ = System.Runtime.InteropServices.Marshal.Release(resultPtr);
                }
                catch (Exception)
                {
                    throw new SharpSevenZipLibraryException("Your 7-zip library does not support this archive type.");
                }

                InitUserInFormat(user, format);
                _inArchives[user][format] = result;
#else
                var createObject = (NativeMethods.CreateObjectDelegate)
                    Marshal.GetDelegateForFunctionPointer(
                        NativeMethods.GetProcAddress(_modulePtr, "CreateObject"),
                        typeof(NativeMethods.CreateObjectDelegate))
                    ?? throw new SharpSevenZipLibraryException();

                object result;
                var interfaceId = typeof(IInArchive).GUID;
                var classId = Formats.InFormatGuids[format];

                try
                {
                    createObject(ref classId, ref interfaceId, out result);
                }
                catch (Exception)
                {
                    throw new SharpSevenZipLibraryException("Your 7-zip library does not support this archive type.");
                }

                InitUserInFormat(user, format);
                _inArchives[user][format] = result as IInArchive;
#endif
            }

            return _inArchives[user][format]!;
        }
    }

    /// <summary>
    /// Gets IOutArchive interface to pack 7-zip archives.
    /// </summary>
    /// <param name="format">Archive format.</param>  
    /// <param name="user">Archive format user.</param>
    public unsafe static IOutArchive OutArchive(OutArchiveFormat format, object user)
    {
        lock (SyncRoot)
        {
            if (_outArchives![user][format] == null)
            {
                if (_modulePtr == IntPtr.Zero)
                {
                    throw new SharpSevenZipLibraryException();
                }

#if NET8_0_OR_GREATER
                var createObject = (delegate*<ref Guid, ref Guid, out nint, int>)
                        NativeMethods.GetProcAddress(_modulePtr, "CreateObject");

                var interfaceId = typeof(IOutArchive).GUID;

                try
                {
                    var classId = Formats.OutFormatGuids[format];
                    createObject(ref classId, ref interfaceId, out nint resultPtr);

                    InitUserOutFormat(user, format);
                    _outArchives[user][format] = (IOutArchive)_comWrappers.GetOrCreateObjectForComInstance(resultPtr, CreateObjectFlags.None);

                    _ = System.Runtime.InteropServices.Marshal.Release(resultPtr);
                }
                catch (Exception)
                {
                    throw new SharpSevenZipLibraryException("Your 7-zip library does not support this archive type.");
                }
#else
                var createObject = (NativeMethods.CreateObjectDelegate)
                    Marshal.GetDelegateForFunctionPointer(
                        NativeMethods.GetProcAddress(_modulePtr, "CreateObject"),
                        typeof(NativeMethods.CreateObjectDelegate));

                var interfaceId = typeof(IOutArchive).GUID;

                try
                {
                    var classId = Formats.OutFormatGuids[format];
                    createObject(ref classId, ref interfaceId, out var result);

                    InitUserOutFormat(user, format);
                    _outArchives[user][format] = result as IOutArchive;
                }
                catch (Exception)
                {
                    throw new SharpSevenZipLibraryException("Your 7-zip library does not support this archive type.");
                }
#endif
            }

            return _outArchives[user][format]!;
        }
    }

    public static void SetLibraryPath(string libraryPath)
    {
        if (_modulePtr != IntPtr.Zero && !Path.GetFullPath(libraryPath).Equals(Path.GetFullPath(_libraryFileName!), StringComparison.OrdinalIgnoreCase))
        {
            throw new SharpSevenZipLibraryException($"can not change the library path while the library \"{_libraryFileName}\" is being used.");
        }

        if (!File.Exists(libraryPath))
        {
            throw new SharpSevenZipLibraryException($"can not change the library path because the file \"{libraryPath}\" does not exist.");
        }

        _libraryFileName = libraryPath;
        _features = null;
    }

    /// <summary>
    /// Attempts to set the path to the 7-Zip native library.
    /// </summary>
    /// <param name="libraryPath">The path to the 7-Zip native library.</param>
    /// <returns>
    /// <see langword="true"/> if the path was set;
    /// <see langword="false"/> if the library has already been loaded and the path was not changed.
    /// </returns>
    /// <exception cref="SharpSevenZipLibraryException">
    /// The specified library file does not exist.
    /// </exception>
    /// <remarks>
    /// This method must use the same synchronization lock as <c>LoadLibrary</c>
    /// to prevent the library path from changing concurrently with library loading.
    /// </remarks>
    public static bool TrySetLibraryPath(string libraryPath)
    {
        lock (SyncRoot)
        {
            // The library is already loaded; keep using the loaded module.
            if (_modulePtr != IntPtr.Zero)
                return false;

            if (!File.Exists(libraryPath))
            {
                throw new SharpSevenZipLibraryException(
                    $"can not change the library path because the file \"{libraryPath}\" does not exist.");
            }

            _libraryFileName = libraryPath;
            _features = null;

            return true;
        }
    }
}
