using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Halva.Package.Core.Models;

namespace Halva.Package.Core.Managers;

public sealed class PackageBuilder(string destinationLocation, string password = "", string ivKey = "")
{
    private readonly int bufferSize = 81920;
    public string Password { get; set; } = password;
    public string IvKey { get; set; } = ivKey;
    /// <summary>
    /// The list of files of the archive.
    /// </summary>
    internal List<TarFileList> FileList { get; set; } = [];
    /// <summary>
    /// Sets the compression level for the archive.
    /// </summary>
    public CompressionLevel CompressionOption { get; set; } = CompressionLevel.Optimal;
    /// <summary>
    /// The destination for the archive file.
    /// </summary>
    public StringBuilder DestinationLocation { get; set; } = new(destinationLocation);

    /// <summary>
    /// Adds a file to the list of files to be archived.
    /// </summary>
    /// <param name="source">The base folder that holds the file.</param>
    /// <param name="fileRelativeLocation">The relative location of the file.</param>
    public void AddFileToList(string source, string fileRelativeLocation)
    {
        string fullPath = Path.Combine(Path.GetFullPath(source), fileRelativeLocation.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"The file '{fullPath}' does not exist.");
        }
        FileList.Add(new TarFileList(fullPath, fileRelativeLocation));
    }

    /// <summary>
    /// Adds files from a folder to the list of files to be archived.
    /// </summary>
    /// <param name="source">The parent folder for the file.</param>
    /// <param name="SourceFolderRelativeLocation">The relative location of the folder that has the files in the parent folder.</param>
    public void AddFilesFromAFolder(string sourceLocation, string SourceFolderRelativeLocation = "")
    {
        string normalizedSourceLocation = Path.GetFullPath(Path.TrimEndingDirectorySeparator(sourceLocation));
        string combinedPath = string.IsNullOrEmpty(SourceFolderRelativeLocation) ? normalizedSourceLocation : Path.Combine(normalizedSourceLocation, SourceFolderRelativeLocation.TrimStart(Path.DirectorySeparatorChar));
        if (!Directory.Exists(combinedPath))
        {
            throw new DirectoryNotFoundException($"The directory '{combinedPath}' does not exist.");
        }
        foreach (string fileEntry in Directory.EnumerateFiles(combinedPath, "*", SearchOption.AllDirectories))
        {
            string relativePath = Path.GetRelativePath(normalizedSourceLocation, fileEntry);
            FileList.Add(new TarFileList(fileEntry, relativePath));
        }
    }


    private const int MaxTrainingData = 16 * 1024 * 1024;
    private const int MaxSampleSize = 1024 * 1024;
    private const int MaxDictionarySize = 5242880;

    private async Task<byte[]?> GenerateZstdDictionaryAsync(CancellationToken abortToken = default)
    {
        // First pass: determine the size of each training sample.
        List<(string Path, int Length)> files = [];
        int totalLength = 0;
        foreach (TarFileList file in FileList)
        {
            abortToken.ThrowIfCancellationRequested();
            FileInfo info = new(file.FileLocation);
            if (!info.Exists || info.Length == 0) continue;
            int length = (int)Math.Min(info.Length, Math.Min(MaxSampleSize, MaxTrainingData - totalLength));
            if (length <= 0) break;
            files.Add((file.FileLocation, length));
            totalLength += length;
        }

        if (totalLength == 0) return null;
        // Second pass: read directly into one contiguous buffer.
        byte[] samples = new byte[totalLength];
        List<int> sampleLengths = [with(files.Count)];

        int offset = 0;

        foreach ((string Path, int Length) file in files)
        {
            abortToken.ThrowIfCancellationRequested();
            await using FileStream stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int remaining = file.Length;
            int sampleStart = offset;

            while (remaining > 0)
            {
                int read = await stream.ReadAsync(samples.AsMemory(offset, remaining), abortToken);
                if (read == 0) break;
                offset += read;
                remaining -= read;
            }
            int actualLength = offset - sampleStart;
            if (actualLength > 0) sampleLengths.Add(actualLength);
        }

        if (offset == 0)
            return null;

        // Dictionary training is CPU-bound.
        return await Task.Run(
            () => TrainZstdDictionary(samples, offset, [.. sampleLengths]), abortToken);
    }

    private byte[]? GenerateZstdDictionary()
    {
        // First pass: determine the size of each training sample.
        List<(string Path, int Length)> files = [];
        int totalLength = 0;
        foreach (TarFileList file in FileList)
        {
            FileInfo info = new(file.FileLocation);
            if (!info.Exists || info.Length == 0) continue;
            int length = (int)Math.Min(info.Length, Math.Min(MaxSampleSize, MaxTrainingData - totalLength));
            if (length <= 0) break;
            files.Add((file.FileLocation, length));
            totalLength += length;
        }

        if (totalLength == 0) return null;
        // Second pass: read directly into one contiguous buffer.
        byte[] samples = new byte[totalLength];
        List<int> sampleLengths = [with(files.Count)];

        int offset = 0;

        foreach ((string Path, int Length) file in files)
        {
            using FileStream stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int remaining = file.Length;
            int sampleStart = offset;

            while (remaining > 0)
            {
                int read = stream.Read(samples.AsSpan(offset, remaining));
                if (read == 0) break;
                offset += read;
                remaining -= read;
            }
            int actualLength = offset - sampleStart;
            if (actualLength > 0) sampleLengths.Add(actualLength);
        }

        if (offset == 0)
            return null;

        // Dictionary training is CPU-bound.
        return TrainZstdDictionary(samples, offset, [.. sampleLengths]);
    }

    private static byte[] TrainZstdDictionary(byte[] samples, int length, int[] sampleLengths) => ZstandardDictionary.Train(samples: samples.AsSpan(0, length), sampleLengths: sampleLengths, maxDictionarySize: MaxDictionarySize);

    public ZstandardDictionary? GenerateZstdDictionary(string output, CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        byte[]? zstdDict = GenerateZstdDictionary();
        if (zstdDict is not null)
        {
            if (!string.IsNullOrWhiteSpace(Password))
            {
                using (FileStream fs = File.Create(output))
                using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateEncryptor(), CryptoStreamMode.Write))
                {
                    cryptoStream.Write(zstdDict, 0, zstdDict.Length);
                }
            }
            else
            {
                File.WriteAllBytes(output, zstdDict);
            }
            return ZstandardDictionary.Create(zstdDict, SetQualityLevel(compressionLevel));
        }
        else return null;
    }

    public async Task<ZstandardDictionary?> GenerateZstdDictionaryAsync(string output, CompressionLevel compressionLevel = CompressionLevel.Optimal, CancellationToken abortToken = default)
    {
        byte[]? zstdDict = await GenerateZstdDictionaryAsync(abortToken);
        if (zstdDict is not null)
        {
            if (!string.IsNullOrWhiteSpace(Password))
            {
                await using (FileStream fs = File.Create(output))
                await using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateEncryptor(), CryptoStreamMode.Write))
                {
                    await cryptoStream.WriteAsync(zstdDict.AsMemory(0, zstdDict.Length), abortToken);
                }
            }
            else
            {
                await File.WriteAllBytesAsync(output, zstdDict, abortToken);

            }
            return ZstandardDictionary.Create(zstdDict, SetQualityLevel(compressionLevel));
        }
        else return null;
    }

    private static int SetQualityLevel(CompressionLevel compressionLevel) => compressionLevel switch
    {
        CompressionLevel.Fastest => 20,
        CompressionLevel.Optimal => 80,
        CompressionLevel.SmallestSize => 100,
        _ => throw new ArgumentOutOfRangeException(nameof(compressionLevel), $"Not expected compression level value: {compressionLevel}"),
    };

    /// <summary>
    /// Creates the archive file with the files added to the list.
    /// </summary>
    /// <param name="withDictionary">Indicates whether to create a dictionary for compression.</param>
    public void Commit(bool withDictionary = false)
    {
        using (FileStream fs = new(DestinationLocation.ToString(), FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan))
        {
            if (withDictionary && CompressionOption != CompressionLevel.NoCompression)
            {
                ZstandardCompressionOptions dictSetup = GetCompressionOptions(CompressionOption);
                if (!string.IsNullOrWhiteSpace(Password))
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        using (ZstandardStream CompressionStream = new(cryptoStream, dictSetup))
                        {
                            using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                            {
                                foreach (TarFileList file in FileList)
                                    _tarBuilder.WriteEntry(file.FileLocation, file.FileEntry);
                            }
                        }
                    }
                else
                    using (ZstandardStream CompressionStream = new(fs, dictSetup))
                    {
                        using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                        {
                            foreach (TarFileList file in FileList)
                                _tarBuilder.WriteEntry(file.FileLocation, file.FileEntry);
                        }
                    }

            }
            else
            {
                if (!string.IsNullOrWhiteSpace(Password))
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        using (ZstandardStream CompressionStream = new(cryptoStream, CompressionOption))
                        {
                            using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                            {
                                foreach (TarFileList file in FileList)
                                    _tarBuilder.WriteEntry(file.FileLocation, file.FileEntry);
                            }
                        }
                    }
                else
                    using (ZstandardStream CompressionStream = new(fs, CompressionOption))
                    {
                        using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                        {
                            foreach (TarFileList file in FileList)
                                _tarBuilder.WriteEntry(file.FileLocation, file.FileEntry);
                        }
                    }
            }
        }
    }

    private ZstandardCompressionOptions GetCompressionOptions(CompressionLevel compressionLevel)
    {
        ZstandardCompressionOptions dictSetup = new();
        string dictFilePath = Path.ChangeExtension(Path.GetFullPath(DestinationLocation.ToString()), ".hdf");
        dictSetup.Dictionary = GenerateZstdDictionary(dictFilePath, compressionLevel);
        dictSetup.AppendChecksum = true;
        if (!File.Exists(dictFilePath))
        {
            throw new FileNotFoundException($"The dictionary file '{dictFilePath}' does not exist.");
        }
        return dictSetup;
    }

    private async Task<ZstandardCompressionOptions> GetCompressionOptionsAsync(CompressionLevel compressionLevel)
    {
        ZstandardCompressionOptions dictSetup = new();
        string dictFilePath = Path.ChangeExtension(Path.GetFullPath(DestinationLocation.ToString()), ".hdf");
        dictSetup.Dictionary = await GenerateZstdDictionaryAsync(dictFilePath, compressionLevel);
        dictSetup.AppendChecksum = true;
        return dictSetup;
    }

    /// <summary>
    /// Creates the archive file with the files added to the list asynchronously.
    /// </summary>
    /// <param name="withDictionary">Indicates whether to create a dictionary for compression.</param>
    /// <param name="abortToken">The cancellation token to abort the task.</param>
    /// <returns>A task that handles the creation of the archive.</returns>
    public async Task CommitAsync(bool withDictionary = false, CancellationToken abortToken = default)
    {
        if (withDictionary && CompressionOption != CompressionLevel.NoCompression)
        {
            ZstandardCompressionOptions dictSetup = await GetCompressionOptionsAsync(CompressionOption);
            using (FileStream fs = new(DestinationLocation.ToString(), FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                if (!string.IsNullOrWhiteSpace(Password))
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        using (ZstandardStream CompressionStream = new(cryptoStream, dictSetup))
                        {
                            using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                            {
                                foreach (TarFileList file in FileList)
                                    await _tarBuilder.WriteEntryAsync(file.FileLocation, file.FileEntry, abortToken);
                            }
                        }
                    }
                else
                    using (ZstandardStream CompressionStream = new(fs, dictSetup))
                    {
                        using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                        {
                            foreach (TarFileList file in FileList)
                                await _tarBuilder.WriteEntryAsync(file.FileLocation, file.FileEntry, abortToken);
                        }
                    }
        }
        else
        {
            using (FileStream fs = new(DestinationLocation.ToString(), FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                if (!string.IsNullOrWhiteSpace(Password))
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        using (ZstandardStream CompressionStream = new(cryptoStream, CompressionOption))
                        {
                            using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                            {
                                foreach (TarFileList file in FileList)
                                    await _tarBuilder.WriteEntryAsync(file.FileLocation, file.FileEntry, abortToken);
                            }
                        }
                    }
                else
                    using (ZstandardStream CompressionStream = new(fs, CompressionOption))
                    {
                        using (TarWriter _tarBuilder = new(CompressionStream, TarEntryFormat.Pax, false))
                        {
                            foreach (TarFileList file in FileList)
                                await _tarBuilder.WriteEntryAsync(file.FileLocation, file.FileEntry, abortToken);
                        }
                    }
        }

    }
}
