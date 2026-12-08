using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Blake3;

namespace Halva.Package.Core.Managers;

public sealed class PackageReader(string packageLocation, string password = "", string ivKey = "")
{
    private const int DefaultBufferSize = 81920;
    public string Password { get; set; } = password;
    public string IvKey { get; set; } = ivKey;
    public string PackageLocation { get; set; } = packageLocation;
    private string DictionaryFilePath => Path.ChangeExtension(Path.GetFullPath(PackageLocation), ".hdf");
    private ZstandardDictionary? _dictionary;

    /// <summary>
    /// Exrtacts a file from the package to the destination path.
    /// </summary>
    /// <param name="fileName">The file you want to extract.</param>
    /// <param name="destinationPath">The destination of the file.</param>
    public void ExtractFile(string fileName, string destinationPath)
    {
        bool isDictionaryAvailable = CheckDictionary();
        string normalizedDestinationPath = Path.GetFullPath(destinationPath);
        using (FileStream fs = new(PackageLocation, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan))
        {
            if (isDictionaryAvailable)
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress, dictionary: _dictionary))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                ExtractFileWorkload(fileName, normalizedDestinationPath, tarReader);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress, dictionary: _dictionary))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            ExtractFileWorkload(fileName, normalizedDestinationPath, tarReader);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                ExtractFileWorkload(fileName, normalizedDestinationPath, tarReader);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            ExtractFileWorkload(fileName, normalizedDestinationPath, tarReader);
                        }
                    }
                }
            }
        }
    }

    private ZstandardDictionary LoadDictionary(string dictFilePath)
    {
        if (!File.Exists(dictFilePath))
        {
            throw new FileNotFoundException($"The dictionary file '{dictFilePath}' does not exist.");
        }
        if (!string.IsNullOrWhiteSpace(Password))
        {
            using (FileStream fs = new(dictFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan))
            {
                using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                {
                    using (MemoryStream ms = new())
                    {
                        cryptoStream.CopyTo(ms);
                        return ZstandardDictionary.Create(ms.ToArray());
                    }
                }
            }
        }
        else
        {
            byte[] dictBytes = File.ReadAllBytes(dictFilePath);
            return ZstandardDictionary.Create(dictBytes);
        }
    }

    private async Task<ZstandardDictionary> LoadDictionaryAsync(string dictFilePath, CancellationToken abortToken = default)
    {
        if (!File.Exists(dictFilePath))
        {
            throw new FileNotFoundException($"The dictionary file '{dictFilePath}' does not exist.");
        }
        if (!string.IsNullOrWhiteSpace(Password))
        {
            using (FileStream fs = new(dictFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                {
                    using (MemoryStream ms = new())
                    {
                        await cryptoStream.CopyToAsync(ms, abortToken);
                        return ZstandardDictionary.Create(ms.ToArray());
                    }
                }
            }
        }
        else
        {
            byte[] dictBytes = await File.ReadAllBytesAsync(dictFilePath, abortToken);
            return ZstandardDictionary.Create(dictBytes);
        }
    }

    private bool CheckDictionary()
    {
        if (File.Exists(DictionaryFilePath) && _dictionary == null)
        {
            _dictionary = LoadDictionary(DictionaryFilePath);
            return true;
        }
        else if (File.Exists(DictionaryFilePath) && _dictionary != null)
        {
            return true;
        }
        else return false;
    }

    private async Task<bool> CheckDictionaryAsync(CancellationToken abortToken = default)
    {
        if (File.Exists(DictionaryFilePath) && _dictionary == null)
        {
            _dictionary = await LoadDictionaryAsync(DictionaryFilePath, abortToken);
            return true;
        }
        else if (File.Exists(DictionaryFilePath) && _dictionary != null)
        {
            return true;
        }
        else return false;
    }

    private static Hash CalcHash(in string filePath)
    {
        using (FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan))
        {
            using (Hasher hasher = Hasher.New())
            {
                byte[] buffer = new byte[131072];
                int bytesRead;
                while ((bytesRead = fs.Read(buffer)) > 0)
                {
                    hasher.Update(buffer.AsSpan()[..bytesRead]);
                }
                return hasher.Finalize();
            }
        }
    }

    private static async Task<Hash> CalcHashAsync(string filePath, CancellationToken abortToken = default)
    {
        using (FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
        {
            using (Hasher hasher = Hasher.New())
            {
                byte[] buffer = new byte[131072];
                int bytesRead;
                while ((bytesRead = await fs.ReadAsync(buffer, abortToken)) > 0)
                {
                    hasher.Update(buffer.AsSpan()[..bytesRead]);
                }
                return hasher.Finalize();
            }
        }
    }

    private static Hash CalcHash(in Stream streamToHash, CancellationToken abortToken = default)
    {
        using (Hasher hasher = Hasher.New())
        {
            byte[] buffer = new byte[131072];
            int bytesRead;
            while ((bytesRead = streamToHash.Read(buffer)) > 0)
            {
                hasher.Update(buffer.AsSpan()[..bytesRead]);
            }
            return hasher.Finalize();
        }
    }

    private static async Task<Hash> CalcHashAsync(Stream stream, CancellationToken abortToken = default)
    {
        using (Hasher hasher = Hasher.New())
        {
            byte[] buffer = new byte[131072];
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer, abortToken)) > 0)
            {
                hasher.Update(buffer.AsSpan()[..bytesRead]);
            }
            return hasher.Finalize();
        }
    }

    private static void ExtractFileWorkload(in string fileName, in string destinationPath, in TarReader tarReader)
    {
        TarEntry entry = tarReader.GetNextEntry();
        while (entry != null)
        {
            if (entry.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                string dir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                entry.ExtractToFile(destinationPath, true);
                break;
            }
            entry = tarReader.GetNextEntry();
        }
    }

    /// <summary>
    /// Exrtacts a file from the package to the destination path asynchronously.
    /// </summary>
    /// <param name="fileName">The file you want to extract.</param>
    /// <param name="destinationPath">The destination of the file.</param>
    /// <param name="abortToken">The cancellation token to abort the operation.</param>
    public async Task ExtractFileAsync(string fileName, string destinationPath, CancellationToken abortToken = default)
    {
        bool isDictionaryAvailable = await CheckDictionaryAsync(abortToken);
        string normalizedDestinationPath = Path.GetFullPath(destinationPath);
        using (FileStream fs = new(PackageLocation, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
        {
            if (isDictionaryAvailable)
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress, dictionary: _dictionary))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                await ExtractFileWorkloadAsync(fileName, normalizedDestinationPath, tarReader, abortToken);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress, dictionary: _dictionary))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            await ExtractFileWorkloadAsync(fileName, normalizedDestinationPath, tarReader, abortToken);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                await ExtractFileWorkloadAsync(fileName, normalizedDestinationPath, tarReader, abortToken);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            await ExtractFileWorkloadAsync(fileName, normalizedDestinationPath, tarReader, abortToken);
                        }
                    }
                }
            }
        }

    }

    private static async Task ExtractFileWorkloadAsync(string fileName, string destinationPath, TarReader tarReader, CancellationToken abortToken)
    {
        TarEntry entry = await tarReader.GetNextEntryAsync(cancellationToken: abortToken);
        while (entry != null)
        {
            if (entry.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                string dir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                await entry.ExtractToFileAsync(destinationPath, true, abortToken);
                break;
            }
            entry = await tarReader.GetNextEntryAsync(cancellationToken: abortToken);
        }
    }

    /// <summary>
    /// Updates the files in the target folder from the archive.
    /// </summary>
    /// <param name="TargetFolder">The folder that has the files that you want to update.</param>
    public void UpdateFromArchive(in string TargetFolder)
    {
        bool isDictionaryAvailable = CheckDictionary();
        string normalizedTargetFolder = Path.GetFullPath(TargetFolder);
        using (FileStream fs = new(PackageLocation, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan))
        {
            if (isDictionaryAvailable)
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress, dictionary: _dictionary))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                UpdateWorkload(in tarReader, in normalizedTargetFolder);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress, dictionary: _dictionary))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            UpdateWorkload(in tarReader, in normalizedTargetFolder);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                UpdateWorkload(in tarReader, in normalizedTargetFolder);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            UpdateWorkload(in tarReader, in normalizedTargetFolder);
                        }
                    }
                }

            }
        }

    }

    private static void UpdateWorkload(in TarReader tarReader, in string targetFolder)
    {
        TarEntry tempEntry;
        while ((tempEntry = tarReader.GetNextEntry(true)) != null)
        {
            if (tempEntry.DataStream == null) continue;

            string normalizedPath = PackageUtilities.NormalizePath(tempEntry.Name).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetName = Path.Combine(targetFolder, normalizedPath);
            if (File.Exists(targetName))
            {
                FileInfo targetInfo = new(targetName);
                // Fast path: if lengths differ, overwrite without hashing
                if (tempEntry.Length != targetInfo.Length)
                {
                    tempEntry.ExtractToFile(targetName, true);
                    continue;
                }

                // Lengths equal -> compute content hash
                Hash hashSource = default;
                Hash destHash = default;
                Parallel.Invoke(() => { hashSource = CalcHash(tempEntry.DataStream); }, () => { destHash = CalcHash(targetName); });
                bool areEqual = hashSource.Equals(destHash);

                // Reset archive stream to allow extraction if needed
                if (!areEqual)
                {
                    tempEntry.DataStream.Position = 0;
                    tempEntry.ExtractToFile(targetName, true);
                }
                else
                {
                    tempEntry.DataStream.Position = 0;
                }
            }
            else
            {
                string dir = Path.GetDirectoryName(targetName);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                tempEntry.ExtractToFile(targetName, true);
            }
        }
    }

    /// <summary>
    /// Updates the files in the target folder from the archive.
    /// </summary>
    /// <param name="TargetFolder">The folder that has the files that you want to update by using file metadata. </param>
    public void FastUpdateFromArchive(string TargetFolder)
    {
        bool isDictionaryAvailable = CheckDictionary();
        string normalizedTargetFolder = Path.GetFullPath(TargetFolder);
        using (FileStream fs = new(PackageLocation, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan))
        {
            if (isDictionaryAvailable)
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress, dictionary: _dictionary))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                FastUpdateWorkload(in tarReader, in normalizedTargetFolder);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress, dictionary: _dictionary))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            FastUpdateWorkload(in tarReader, in normalizedTargetFolder);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                FastUpdateWorkload(in tarReader, in normalizedTargetFolder);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            FastUpdateWorkload(in tarReader, in normalizedTargetFolder);
                        }
                    }
                }
            }
        }
    }


    private static void FastUpdateWorkload(in TarReader tarReader, in string TargetFolder)
    {
        TarEntry tempEntry;
        while ((tempEntry = tarReader.GetNextEntry(false)) != null)
        {
            string normalizedPath = PackageUtilities.NormalizePath(tempEntry.Name).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetName = Path.Combine(TargetFolder, normalizedPath);

            if (File.Exists(targetName))
            {
                FileInfo targetFile = new(targetName);
                // Use length and modification time as a cheap heuristic
                if (tempEntry.Length != targetFile.Length || tempEntry.ModificationTime > targetFile.LastWriteTimeUtc)
                {
                    tempEntry.ExtractToFile(targetName, true);
                }
            }
            else
            {
                string dirPath = Path.GetDirectoryName(targetName);
                if (!string.IsNullOrEmpty(dirPath) && !Directory.Exists(dirPath))
                {
                    Directory.CreateDirectory(dirPath);
                }
                tempEntry.ExtractToFile(targetName, true);
            }
        }
    }

    /// <summary>
    /// Updates the files in the target folder from the archive asynchronously.
    /// </summary>
    /// <param name="TargetFolder">The folder that has the files that you want to update.</param>
    /// <param name="abortToken">The cancellation token to abort the operation.</param>
    public async Task UpdateFromArchiveAsync(string TargetFolder, CancellationToken abortToken = default)
    {
        bool isDictionaryAvailable = await CheckDictionaryAsync(abortToken);
        string normalizedTargetFolder = Path.GetFullPath(TargetFolder);
        using (FileStream fs = new(PackageLocation, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
            if (isDictionaryAvailable)
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress, dictionary: _dictionary))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                await UpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                            }
                        }
                    }

                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress, dictionary: _dictionary))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            await UpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                await UpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                            }
                        }
                    }

                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            await UpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                        }
                    }
                }
            }
    }

    private static async Task UpdateWorkloadAsync(TarReader tarReader, string targetFolder, CancellationToken abortToken = default)
    {
        TarEntry tempEntry;
        while ((tempEntry = await tarReader.GetNextEntryAsync(true, abortToken)) != null)
        {
            if (tempEntry.DataStream == null) continue;
            string normalizedPath = PackageUtilities.NormalizePath(tempEntry.Name).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetName = Path.Combine(targetFolder, normalizedPath);

            if (File.Exists(targetName))
            {
                FileInfo targetInfo = new(targetName);
                if (tempEntry.Length != targetInfo.Length)
                {
                    await tempEntry.ExtractToFileAsync(targetName, true, abortToken);
                    continue;
                }

                Task<Hash> archiveHash = CalcHashAsync(tempEntry.DataStream, abortToken);
                Task<Hash> targetHash = CalcHashAsync(targetName, abortToken);
                await Task.WhenAll(archiveHash, targetHash);
                bool areEqual = archiveHash.Result.Equals(targetHash.Result);

                if (!areEqual)
                {
                    tempEntry.DataStream.Position = 0;
                    await tempEntry.ExtractToFileAsync(targetName, true, abortToken);
                }
                else
                {
                    tempEntry.DataStream.Position = 0;
                }
            }
            else
            {
                string dir = Path.GetDirectoryName(targetName);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                await tempEntry.ExtractToFileAsync(targetName, true, abortToken);
            }
        }
    }

    /// <summary>
    /// Updates the files in the target folder from the archive asynchronously by checking the metadata. This is suitable for cases where accuracy isn't required.
    /// </summary>
    /// <param name="TargetFolder">The folder that has the files that you want to update.</param>
    /// <param name="abortToken">The cancellation token to abort the operation.</param>
    public async Task FastUpdateFromArchiveAsync(string TargetFolder, CancellationToken abortToken = default)
    {
        bool isDictionaryAvailable = await CheckDictionaryAsync(abortToken);
        string normalizedTargetFolder = Path.GetFullPath(TargetFolder);
        using (FileStream fs = new(PackageLocation, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
            if (isDictionaryAvailable)
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress, dictionary: _dictionary))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                await FastUpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress, dictionary: _dictionary))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            await FastUpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(Password) && !string.IsNullOrWhiteSpace(Password))
                {
                    using (CryptoStream cryptoStream = new(fs, PackageUtilities.GetEncryptionKey(Password, IvKey).CreateDecryptor(), CryptoStreamMode.Read))
                    {
                        using (ZstandardStream decompressionStream = new(cryptoStream, CompressionMode.Decompress))
                        {
                            using (TarReader tarReader = new(decompressionStream))
                            {
                                await FastUpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                            }
                        }
                    }
                }
                else
                {
                    using (ZstandardStream decompressionStream = new(fs, CompressionMode.Decompress))
                    {
                        using (TarReader tarReader = new(decompressionStream))
                        {
                            await FastUpdateWorkloadAsync(tarReader, normalizedTargetFolder, abortToken);
                        }
                    }
                }
            }
    }

    private static async Task FastUpdateWorkloadAsync(TarReader tarReader, string TargetFolder, CancellationToken abortToken = default)
    {
        TarEntry tempEntry;
        do
        {
            tempEntry = await tarReader.GetNextEntryAsync(false, abortToken);
            if (tempEntry == null) continue;

            string normalizedPath = PackageUtilities.NormalizePath(tempEntry.Name).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetName = Path.Combine(TargetFolder, normalizedPath);
            if (File.Exists(targetName))
            {
                FileInfo targetFile = new(targetName);
                if (tempEntry.Length != targetFile.Length || tempEntry.ModificationTime > targetFile.LastWriteTimeUtc)
                {
                    await tempEntry.ExtractToFileAsync(targetName, true, abortToken);
                }
            }
            else
            {
                string dirPath = Path.GetDirectoryName(targetName);
                if (!string.IsNullOrEmpty(dirPath) && !Directory.Exists(dirPath))
                {
                    Directory.CreateDirectory(dirPath);
                }
                await tempEntry.ExtractToFileAsync(targetName, true, abortToken);
            }

        }
        while (tempEntry != null);
    }

}