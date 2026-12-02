using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Hodozip.Core.Tests;

public sealed class FastPathTests : IDisposable
{
    private readonly string _root;

    public FastPathTests()
    {
        EncodingSetup.EnsureRegistered();
        _root = Path.Combine(
            Path.GetTempPath(),
            "HodozipFastPathTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // テスト後の後片付け失敗は無視する。
        }
    }

    [Fact]
    public void Plan_RespectsThresholdAndSpoolBudget()
    {
        var modified = DateTime.Now;
        var entries = new List<CompressionEntry>
        {
            new("dir", "dir", 0, modified, IsDirectory: true),
            new("empty", "empty", 0, modified, IsDirectory: false),
            new("at-limit", "at-limit", ZipFastPath.SpoolThresholdBytes, modified, IsDirectory: false),
            new("over-limit", "over-limit", ZipFastPath.SpoolThresholdBytes + 1, modified, IsDirectory: false),
        };

        var plan = ZipFastPath.CreatePlan(entries);

        Assert.Equal(new[] { 1, 2 }, plan.Candidates);
        Assert.Equal(Math.Clamp(Environment.ProcessorCount, 1, ZipFastPath.MaxParallelism), plan.Parallelism);

        const long threeMiB = 3L * 1024L * 1024L;
        var budgetEntries = Enumerable
            .Range(0, 171)
            .Select(index => new CompressionEntry(
                $"p{index}",
                $"p{index}",
                threeMiB,
                modified,
                IsDirectory: false))
            .ToList();

        var budgetPlan = ZipFastPath.CreatePlan(budgetEntries);

        Assert.Equal(170, budgetPlan.Candidates.Count);
    }

    [Fact]
    public async Task FastPath_StreamsEntriesAboveThreshold()
    {
        var source = Path.Combine(_root, "Mixed");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(
            Path.Combine(source, "small.txt"),
            Encoding.UTF8.GetBytes("small payload"));
        var large = new byte[5 * 1024 * 1024];
        new Random(20261202).NextBytes(large);
        await File.WriteAllBytesAsync(Path.Combine(source, "large.bin"), large);

        var output = Path.Combine(_root, "mixed.zip");
        var result = await new SharpCompressCompressor().CompressAsync(
            new CompressionRequest(new[] { source }, output));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CompressionFastPathStatus.Used, result.FastPathStatus);

        using var archive = ZipFile.OpenRead(output);
        var small = archive.GetEntry("Mixed/small.txt");
        var largeEntry = archive.GetEntry("Mixed/large.bin");
        Assert.NotNull(small);
        Assert.NotNull(largeEntry);
        Assert.Equal("small payload", await ReadTextAsync(small!));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(large)),
            await HashEntryAsync(largeEntry!));

        // 4 GiB 未満のストリーム entry は ZIP64 を使わず、通常のローカル
        // ヘッダーへ CRC とサイズを直接書き戻す。
        var bytes = await File.ReadAllBytesAsync(output);
        var largeRecord = ReadCentralDirectory(bytes).Single(x => x.Name == "Mixed/large.bin");
        Assert.Equal(20, largeRecord.VersionNeeded);
        Assert.Equal((uint)large.Length, largeRecord.UncompressedSize);
        Assert.True(largeRecord.CompressedSize > 0);
        var localOffset = (int)largeRecord.LocalOffset;
        Assert.Equal(20, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(localOffset + 4)));
        Assert.Equal(
            largeRecord.CompressedSize,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(localOffset + 18)));
        Assert.Equal(
            largeRecord.UncompressedSize,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(localOffset + 22)));
    }

    [Fact]
    public async Task FastPath_MatchesLegacyForTwentyThreeEntries()
    {
        var source = Path.Combine(_root, "TwentyThree");
        Directory.CreateDirectory(source);
        for (var index = 0; index < 23; index++)
        {
            var directory = Path.Combine(source, $"group{index % 4}");
            Directory.CreateDirectory(directory);
            var name = index % 3 == 0
                ? $"日本語_{index:00}.txt"
                : $"file_{index:00}.txt";
            var length = (index * 7919) % 50_000;
            var data = new byte[length];
            new Random(index).NextBytes(data);
            await File.WriteAllBytesAsync(Path.Combine(directory, name), data);
        }

        Directory.CreateDirectory(Path.Combine(source, "empty", "nested"));

        var fastPath = Path.Combine(_root, "fast.zip");
        var legacyPath = Path.Combine(_root, "legacy.zip");
        var entries = CompressionPlanner.Plan(new[] { source }, fastPath);
        var totalBytes = entries.Where(x => !x.IsDirectory).Sum(x => x.Length);
        var options = new CompressionOptions
        {
            Format = ArchiveCreationFormat.Zip,
            Level = ArchiveCompressionLevel.Normal,
        };

        Assert.True(ZipFastPath.TryCreatePlan(entries, out var plan));

        await using (var stream = File.Create(fastPath))
        {
            ZipFastPath.Write(
                stream,
                entries,
                options,
                plan,
                totalBytes,
                fastPath,
                CancellationToken.None);
        }

        await using (var stream = File.Create(legacyPath))
        {
            SharpCompressCompressor.WriteZipLegacy(
                stream,
                entries,
                options,
                password: null,
                totalBytes,
                legacyPath,
                CancellationToken.None);
        }

        var fastEntries = await ReadEntriesAsync(fastPath);
        var legacyEntries = await ReadEntriesAsync(legacyPath);

        Assert.Equal(
            legacyEntries.Select(x => x.Name),
            fastEntries.Select(x => x.Name));
        Assert.Equal(
            legacyEntries.Select(x => x.Length),
            fastEntries.Select(x => x.Length));
        Assert.Equal(
            legacyEntries.Select(x => x.Hash),
            fastEntries.Select(x => x.Hash));

        foreach (var entry in entries.Where(x => !x.IsDirectory))
        {
            var archived = fastEntries.Single(x => x.Name == entry.EntryPath);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(entry.SourcePath))),
                archived.Hash);
        }
    }

    [Fact]
    public async Task FastPath_WritesEmptyFileAsStored()
    {
        var source = Path.Combine(_root, "EmptyFile");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "empty.bin"), Array.Empty<byte>());
        await File.WriteAllTextAsync(Path.Combine(source, "text.txt"), "content");

        var output = Path.Combine(_root, "empty-file.zip");
        var result = await new SharpCompressCompressor().CompressAsync(
            new CompressionRequest(new[] { source }, output));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CompressionFastPathStatus.Used, result.FastPathStatus);

        var entries = ReadCentralDirectory(await File.ReadAllBytesAsync(output));
        var empty = entries.Single(x => x.Name == "EmptyFile/empty.bin");
        Assert.Equal(0, empty.Method);
        Assert.Equal(0u, empty.Crc);
        Assert.Equal(0u, empty.CompressedSize);
        Assert.Equal(0u, empty.UncompressedSize);
    }

    [Fact]
    public async Task Progress_IsMonotonicAndCompletes()
    {
        var source = Path.Combine(_root, "Progress");
        Directory.CreateDirectory(source);
        for (var index = 0; index < 12; index++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(source, $"file{index:00}.txt"),
                new string((char)('a' + index % 26), 1024 + index * 37));
        }

        var reports = new List<CompressionProgress>();
        var output = Path.Combine(_root, "progress.zip");
        var result = await new SharpCompressCompressor().CompressAsync(
            new CompressionRequest(
                new[] { source },
                output,
                new CompressionOptions
                {
                    Progress = new InlineProgress<CompressionProgress>(reports.Add),
                }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CompressionFastPathStatus.Used, result.FastPathStatus);
        Assert.NotEmpty(reports);
        Assert.All(reports, report => Assert.Equal(result.SourceBytes, report.TotalBytes));
        Assert.True(IsMonotonic(reports.Select(x => x.ProcessedBytes)));
        Assert.Equal(result.SourceBytes, reports[^1].ProcessedBytes);
    }

    [Fact]
    public async Task StoreAndPassword_ReportNotApplicable()
    {
        var source = Path.Combine(_root, "Modes");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "content");

        var store = await new SharpCompressCompressor().CompressAsync(
            new CompressionRequest(
                new[] { source },
                Path.Combine(_root, "store.zip"),
                new CompressionOptions { Level = ArchiveCompressionLevel.Store }));
        var password = await new SharpCompressCompressor().CompressAsync(
            new CompressionRequest(
                new[] { source },
                Path.Combine(_root, "password.zip"),
                new CompressionOptions { Password = "Passw0rd!" }));

        Assert.True(store.Success, store.ErrorMessage);
        Assert.True(password.Success, password.ErrorMessage);
        Assert.Equal(CompressionFastPathStatus.NotApplicable, store.FastPathStatus);
        Assert.Equal(CompressionFastPathStatus.NotApplicable, password.FastPathStatus);
    }

    private static List<CentralEntry> ReadCentralDirectory(byte[] bytes)
    {
        var eocd = -1;
        for (var index = bytes.Length - 22; index >= 0; index--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index)) == 0x06054b50)
            {
                eocd = index;
                break;
            }
        }

        Assert.True(eocd >= 0, "EOCD が見つかりません。");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(eocd + 10));
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eocd + 16));
        var entries = new List<CentralEntry>(count);
        for (var index = 0; index < count; index++)
        {
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            Assert.Equal(0x02014b50u, signature);
            var versionNeeded = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 6));
            var method = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 10));
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 16));
            var compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 20));
            var uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 24));
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 32));
            var localOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 42));
            var name = Encoding.UTF8.GetString(bytes, offset + 46, nameLength);
            entries.Add(new CentralEntry(
                name,
                versionNeeded,
                method,
                crc,
                compressedSize,
                uncompressedSize,
                localOffset));
            offset += 46 + nameLength + extraLength + commentLength;
        }

        return entries;
    }

    private static async Task<List<EntrySnapshot>> ReadEntriesAsync(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var result = new List<EntrySnapshot>(archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            result.Add(new EntrySnapshot(
                entry.FullName,
                entry.Length,
                await HashEntryAsync(entry)));
        }

        return result;
    }

    private static async Task<string> HashEntryAsync(ZipArchiveEntry entry)
    {
        await using var stream = entry.Open();
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static async Task<string> ReadTextAsync(ZipArchiveEntry entry)
    {
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static bool IsMonotonic(IEnumerable<long> values)
    {
        long previous = -1;
        foreach (var value in values)
        {
            if (value < previous)
            {
                return false;
            }

            previous = value;
        }

        return true;
    }

    private sealed record EntrySnapshot(string Name, long Length, string Hash);

    private sealed record CentralEntry(
        string Name,
        ushort VersionNeeded,
        ushort Method,
        uint Crc,
        uint CompressedSize,
        uint UncompressedSize,
        uint LocalOffset);

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _action;

        public InlineProgress(Action<T> action)
        {
            _action = action;
        }

        public void Report(T value) => _action(value);
    }
}
