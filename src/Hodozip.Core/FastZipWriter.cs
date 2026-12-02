using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace Hodozip.Core;

/// <summary>
/// パスワードなし ZIP の高速経路。小さいファイルは並列に読み込み・CRC 計算・
/// Deflate 圧縮してメモリに保持し、書き出しは常にエントリ順で逐次行う。
/// 大きいファイルは従来どおり読みながら書き出す。
/// </summary>
internal static class ZipFastPath
{
    internal const long SpoolThresholdBytes = 4L * 1024 * 1024;
    internal const long SpoolBudgetBytes = 512L * 1024L * 1024L;
    internal const int MaxParallelism = 8;

    private const int CopyBufferSize = 81920;

    public static bool TryCreatePlan(
        IReadOnlyList<CompressionEntry> entries,
        out FastZipPlan plan)
    {
        plan = CreatePlan(entries);
        return plan.Candidates.Count > 0;
    }

    public static FastZipPlan CreatePlan(IReadOnlyList<CompressionEntry> entries)
    {
        var candidates = new List<int>();
        long reserved = 0;

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.IsDirectory || entry.Length > SpoolThresholdBytes)
            {
                continue;
            }

            // 入力サイズを保持量の上限として予約する。Deflate 後のサイズは
            // これを超えないため、512 MiB の上限を安全側で守れる。
            if (reserved + entry.Length > SpoolBudgetBytes)
            {
                continue;
            }

            reserved += entry.Length;
            candidates.Add(index);
        }

        return new FastZipPlan(
            candidates,
            Math.Clamp(Environment.ProcessorCount, 1, MaxParallelism));
    }

    public static void Write(
        FileStream output,
        IReadOnlyList<CompressionEntry> entries,
        CompressionOptions options,
        FastZipPlan plan,
        long totalBytes,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var reporter = new CompressionProgressReporter(
            options.Progress,
            totalBytes,
            outputPath);

        var spooled = Spool(entries, plan, options.Level, reporter, cancellationToken);
        long spooledBytes = 0;
        foreach (var index in plan.Candidates)
        {
            spooledBytes += entries[index].Length;
        }

        var writer = new FastZipWriter(
            output,
            options,
            reporter,
            spooledBytes,
            totalBytes);
        writer.Write(entries, spooled, cancellationToken);
    }

    private static SpooledEntry?[] Spool(
        IReadOnlyList<CompressionEntry> entries,
        FastZipPlan plan,
        ArchiveCompressionLevel level,
        CompressionProgressReporter reporter,
        CancellationToken cancellationToken)
    {
        var results = new SpooledEntry?[entries.Count];
        if (plan.Candidates.Count == 0)
        {
            return results;
        }

        long completedBytes = 0;
        try
        {
            Parallel.For(
                0,
                plan.Candidates.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = plan.Parallelism,
                    CancellationToken = cancellationToken,
                },
                candidateIndex =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var entryIndex = plan.Candidates[candidateIndex];
                    var entry = entries[entryIndex];
                    var spooled = SpoolEntry(entry, level, cancellationToken);
                    results[entryIndex] = spooled;

                    var processed = Interlocked.Add(ref completedBytes, entry.Length);
                    reporter.Report(
                        processed,
                        entry.EntryPath,
                        entry.Length,
                        entry.Length,
                        force: true);
                });
        }
        catch (AggregateException ex)
        {
            var flattened = ex.Flatten();
            if (flattened.InnerExceptions.Count == 1)
            {
                throw flattened.InnerExceptions[0];
            }

            throw flattened;
        }

        return results;
    }

    private static SpooledEntry SpoolEntry(
        CompressionEntry entry,
        ArchiveCompressionLevel level,
        CancellationToken cancellationToken)
    {
        using var source = new FileStream(
            entry.SourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.SequentialScan);

        var capacity = (int)Math.Min(entry.Length, 256 * 1024);
        using var compressed = new MemoryStream(Math.Max(capacity, 256));
        var crc = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);

        try
        {
            using (var deflate = new DeflateStream(
                compressed,
                level == ArchiveCompressionLevel.Maximum
                    ? CompressionLevel.SmallestSize
                    : CompressionLevel.Optimal,
                leaveOpen: true))
            {
                long remaining = entry.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var read = source.Read(
                        buffer,
                        0,
                        (int)Math.Min(buffer.Length, remaining));
                    if (read <= 0)
                    {
                        throw new EndOfStreamException("圧縮中にファイルの終端へ到達しました。");
                    }

                    crc.Update(buffer.AsSpan(0, read));
                    deflate.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new SpooledEntry(
            compressed.ToArray(),
            crc.Value,
            entry.Length);
    }
}

internal sealed record FastZipPlan(
    IReadOnlyList<int> Candidates,
    int Parallelism);

internal sealed record SpooledEntry(
    byte[] Data,
    uint Crc,
    long UncompressedSize);

internal sealed class FastZipWriter
{
    private const int CopyBufferSize = 81920;
    private const ushort Utf8Flag = 0x0800;

    // Deflate の最悪ケースでも 4 GiB 直下の入力が 4 GiB を超えないよう余裕を取る。
    private const long Zip64ThresholdBytes = uint.MaxValue - (16L * 1024 * 1024);

    private readonly FileStream _output;
    private readonly bool _utf8;
    private readonly Encoding _nameEncoding;
    private readonly bool _macOsCompatible;
    private readonly ArchiveCompressionLevel _level;
    private readonly CompressionProgressReporter _reporter;
    private readonly long _spooledBytes;
    private readonly long _totalBytes;
    private readonly List<CentralRecord> _records = new();

    public FastZipWriter(
        FileStream output,
        CompressionOptions options,
        CompressionProgressReporter reporter,
        long spooledBytes,
        long totalBytes)
    {
        _output = output;
        _utf8 = options.MacOsCompatible || options.ZipNameEncoding == ZipNameEncoding.Utf8;
        _nameEncoding = _utf8
            ? Encoding.UTF8
            : Encoding.GetEncoding(932);
        _macOsCompatible = options.MacOsCompatible;
        _level = options.Level;
        _reporter = reporter;
        _spooledBytes = spooledBytes;
        _totalBytes = totalBytes;
    }

    public void Write(
        IReadOnlyList<CompressionEntry> entries,
        SpooledEntry?[] spooled,
        CancellationToken cancellationToken)
    {
        long streamedBytes = 0;
        string lastFile = string.Empty;

        for (var index = 0; index < entries.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = entries[index];
            var entryPath = _macOsCompatible
                ? entry.EntryPath.Normalize(NormalizationForm.FormC)
                : entry.EntryPath;
            if (entry.IsDirectory)
            {
                entryPath = entryPath.TrimEnd('/') + "/";
            }

            var nameBytes = _nameEncoding.GetBytes(entryPath);
            if (nameBytes.Length > ushort.MaxValue)
            {
                throw new InvalidOperationException("ZIP エントリ名が長すぎます。");
            }

            var (dosTime, dosDate) = ToDosTime(entry.ModifiedTime);
            var localOffset = _output.Position;

            if (entry.IsDirectory)
            {
                WriteLocalHeader(
                    nameBytes,
                    versionNeeded: 20,
                    flags: _utf8 ? Utf8Flag : (ushort)0,
                    method: 0,
                    dosTime,
                    dosDate,
                    crc: 0,
                    compressedSize: 0,
                    uncompressedSize: 0,
                    extra: ReadOnlySpan<byte>.Empty);
                AddRecord(
                    nameBytes,
                    versionNeeded: 20,
                    flags: _utf8 ? Utf8Flag : (ushort)0,
                    method: 0,
                    dosTime,
                    dosDate,
                    crc: 0,
                    compressedSize: 0,
                    uncompressedSize: 0,
                    localOffset,
                    isDirectory: true);
                continue;
            }

            lastFile = entryPath;
            var spooledEntry = spooled[index];
            if (spooledEntry is not null)
            {
                WriteSpooledEntry(
                    entry,
                    nameBytes,
                    dosTime,
                    dosDate,
                    localOffset,
                    spooledEntry);
            }
            else
            {
                streamedBytes += WriteStreamedEntry(
                    entry,
                    nameBytes,
                    dosTime,
                    dosDate,
                    localOffset,
                    streamedBytes,
                    cancellationToken);
            }

            _reporter.Report(
                _spooledBytes + streamedBytes,
                entryPath,
                entry.Length,
                entry.Length,
                force: true);
        }

        WriteCentralDirectory();
        _reporter.Report(_totalBytes, lastFile, 0, 0, force: true);
    }

    private void WriteSpooledEntry(
        CompressionEntry entry,
        byte[] nameBytes,
        ushort dosTime,
        ushort dosDate,
        long localOffset,
        SpooledEntry spooled)
    {
        var flags = _utf8 ? Utf8Flag : (ushort)0;

        // 空ファイルは 0 バイトの Deflate データになってしまい、7-Zip が
        // "Data Error" にする。従来経路と同じく Stored で書く。
        var isStored = spooled.UncompressedSize == 0;
        var method = isStored ? (ushort)0 : (ushort)8;
        var compressedSize = isStored ? 0 : spooled.Data.Length;
        var uncompressedSize = spooled.UncompressedSize;
        var needsZip64 = (long)compressedSize >= uint.MaxValue || uncompressedSize >= uint.MaxValue;
        var versionNeeded = (ushort)(needsZip64 ? 45 : 20);

        Span<byte> extra = stackalloc byte[20];
        var extraLength = 0;
        if (needsZip64)
        {
            WriteZip64Extra(extra, uncompressedSize, compressedSize, offset: null);
            extraLength = 20;
        }

        WriteLocalHeader(
            nameBytes,
            versionNeeded,
            flags,
            method,
            dosTime,
            dosDate,
            spooled.Crc,
            needsZip64 ? uint.MaxValue : (uint)compressedSize,
            needsZip64 ? uint.MaxValue : (uint)uncompressedSize,
            extra[..extraLength]);
        if (!isStored)
        {
            _output.Write(spooled.Data);
        }

        AddRecord(
            nameBytes,
            versionNeeded,
            flags,
            method,
            dosTime,
            dosDate,
            spooled.Crc,
            compressedSize,
            uncompressedSize,
            localOffset,
            isDirectory: false,
            forceZip64: needsZip64);
    }

    private long WriteStreamedEntry(
        CompressionEntry entry,
        byte[] nameBytes,
        ushort dosTime,
        ushort dosDate,
        long localOffset,
        long streamedBefore,
        CancellationToken cancellationToken)
    {
        var flags = _utf8 ? Utf8Flag : (ushort)0;
        var useZip64 = entry.Length >= Zip64ThresholdBytes;
        var versionNeeded = (ushort)(useZip64 ? 45 : 20);

        Span<byte> extra = stackalloc byte[20];
        var extraLength = 0;
        if (useZip64)
        {
            WriteZip64Extra(extra, uncompressedSize: 0, compressedSize: 0, offset: null);
            extraLength = 20;
        }

        WriteLocalHeader(
            nameBytes,
            versionNeeded,
            flags,
            method: 8,
            dosTime,
            dosDate,
            crc: 0,
            compressedSize: useZip64 ? uint.MaxValue : 0u,
            uncompressedSize: useZip64 ? uint.MaxValue : 0u,
            extra[..extraLength]);

        var dataStart = _output.Position;
        var crc = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);

        try
        {
            using (var deflate = new DeflateStream(
                _output,
                _level == ArchiveCompressionLevel.Maximum
                    ? CompressionLevel.SmallestSize
                    : CompressionLevel.Optimal,
                leaveOpen: true))
            using (var source = new FileStream(
                entry.SourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CopyBufferSize,
                FileOptions.SequentialScan))
            {
                long remaining = entry.Length;
                long fileProcessed = 0;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var read = source.Read(
                        buffer,
                        0,
                        (int)Math.Min(buffer.Length, remaining));
                    if (read <= 0)
                    {
                        throw new EndOfStreamException("圧縮中にファイルの終端へ到達しました。");
                    }

                    crc.Update(buffer.AsSpan(0, read));
                    deflate.Write(buffer, 0, read);
                    remaining -= read;
                    fileProcessed += read;

                    _reporter.Report(
                        _spooledBytes + streamedBefore + fileProcessed,
                        entry.EntryPath,
                        fileProcessed,
                        entry.Length,
                        force: false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var compressedSize = _output.Position - dataStart;
        if (useZip64)
        {
            PatchStreamedLocalHeader64(
                localOffset,
                nameBytes.Length,
                crc.Value,
                entry.Length,
                compressedSize);
        }
        else
        {
            PatchStreamedLocalHeader32(
                localOffset,
                crc.Value,
                entry.Length,
                compressedSize);
        }

        AddRecord(
            nameBytes,
            versionNeeded,
            flags,
            method: 8,
            dosTime,
            dosDate,
            crc.Value,
            compressedSize,
            entry.Length,
            localOffset,
            isDirectory: false,
            forceZip64: useZip64);

        return entry.Length;
    }

    private void WriteLocalHeader(
        byte[] nameBytes,
        ushort versionNeeded,
        ushort flags,
        ushort method,
        ushort dosTime,
        ushort dosDate,
        uint crc,
        uint compressedSize,
        uint uncompressedSize,
        ReadOnlySpan<byte> extra)
    {
        Span<byte> header = stackalloc byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], versionNeeded);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], method);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], dosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], dosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[14..], crc);
        BinaryPrimitives.WriteUInt32LittleEndian(header[18..], compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[22..], uncompressedSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[26..], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[28..], (ushort)extra.Length);

        _output.Write(header);
        _output.Write(nameBytes);
        _output.Write(extra);
    }

    private void PatchStreamedLocalHeader32(
        long localOffset,
        uint crc,
        long uncompressedSize,
        long compressedSize)
    {
        if (compressedSize >= uint.MaxValue || uncompressedSize >= uint.MaxValue)
        {
            throw new InvalidOperationException("ZIP64 が必要なサイズです。");
        }

        var end = _output.Position;
        Span<byte> values = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(values, crc);
        BinaryPrimitives.WriteUInt32LittleEndian(values[4..], (uint)compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(values[8..], (uint)uncompressedSize);
        _output.Position = localOffset + 14;
        _output.Write(values);
        _output.Position = end;
    }

    private void PatchStreamedLocalHeader64(
        long localOffset,
        int nameLength,
        uint crc,
        long uncompressedSize,
        long compressedSize)
    {
        var end = _output.Position;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crcBytes, crc);
        _output.Position = localOffset + 14;
        _output.Write(crcBytes);

        Span<byte> sizes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(sizes, uncompressedSize);
        BinaryPrimitives.WriteInt64LittleEndian(sizes[8..], compressedSize);
        _output.Position = localOffset + 30 + nameLength + 4;
        _output.Write(sizes);

        _output.Position = end;
    }

    private void AddRecord(
        byte[] nameBytes,
        ushort versionNeeded,
        ushort flags,
        ushort method,
        ushort dosTime,
        ushort dosDate,
        uint crc,
        long compressedSize,
        long uncompressedSize,
        long localOffset,
        bool isDirectory,
        bool forceZip64 = false)
    {
        _records.Add(new CentralRecord(
            nameBytes,
            versionNeeded,
            flags,
            method,
            dosTime,
            dosDate,
            crc,
            compressedSize,
            uncompressedSize,
            localOffset,
            isDirectory,
            forceZip64));
    }

    private void WriteCentralDirectory()
    {
        var centralStart = _output.Position;
        Span<byte> extra = stackalloc byte[28];
        Span<byte> header = stackalloc byte[46];

        foreach (var record in _records)
        {
            var needsSize64 =
                record.ForceZip64 ||
                record.CompressedSize >= uint.MaxValue ||
                record.UncompressedSize >= uint.MaxValue;
            var needsOffset64 = record.ForceZip64 || record.LocalHeaderOffset >= uint.MaxValue;
            var needsZip64 = needsSize64 || needsOffset64;

            var extraLength = 0;
            if (needsZip64)
            {
                WriteCentralZip64Extra(
                    extra,
                    record,
                    needsSize64,
                    needsOffset64);
                extraLength = 4 + (needsSize64 ? 16 : 0) + (needsOffset64 ? 8 : 0);
            }

            var versionNeeded = needsZip64
                ? (ushort)Math.Max((int)record.VersionNeeded, 45)
                : record.VersionNeeded;

            BinaryPrimitives.WriteUInt32LittleEndian(header, 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], 0x0033);
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], versionNeeded);
            BinaryPrimitives.WriteUInt16LittleEndian(header[8..], record.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(header[10..], record.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(header[12..], record.DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(header[14..], record.DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..], record.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(
                header[20..],
                needsSize64 ? uint.MaxValue : (uint)record.CompressedSize);
            BinaryPrimitives.WriteUInt32LittleEndian(
                header[24..],
                needsSize64 ? uint.MaxValue : (uint)record.UncompressedSize);
            BinaryPrimitives.WriteUInt16LittleEndian(header[28..], (ushort)record.NameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(header[30..], (ushort)extraLength);
            BinaryPrimitives.WriteUInt16LittleEndian(header[32..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(header[36..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header[38..], record.IsDirectory ? 0x10u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(
                header[42..],
                needsOffset64 ? uint.MaxValue : (uint)record.LocalHeaderOffset);

            _output.Write(header);
            _output.Write(record.NameBytes);
            _output.Write(extra[..extraLength]);
        }

        var centralSize = _output.Position - centralStart;
        WriteEndRecords(centralStart, centralSize);
    }

    private void WriteEndRecords(long centralStart, long centralSize)
    {
        var count = _records.Count;
        var needsZip64 =
            count >= ushort.MaxValue ||
            centralStart >= uint.MaxValue ||
            centralSize >= uint.MaxValue;

        if (!needsZip64)
        {
            WriteEndOfCentralDirectory(
                entriesOnDisk: (ushort)count,
                totalEntries: (ushort)count,
                centralSize: (uint)centralSize,
                centralOffset: (uint)centralStart);
            return;
        }

        var zip64Offset = _output.Position;
        Span<byte> zip64 = stackalloc byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(zip64, 0x06064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64[4..], 44);
        BinaryPrimitives.WriteUInt16LittleEndian(zip64[12..], 45);
        BinaryPrimitives.WriteUInt16LittleEndian(zip64[14..], 45);
        BinaryPrimitives.WriteUInt32LittleEndian(zip64[16..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(zip64[20..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64[24..], (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64[32..], (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64[40..], (ulong)centralSize);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64[48..], (ulong)centralStart);
        _output.Write(zip64);

        Span<byte> locator = stackalloc byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, 0x07064b50);
        BinaryPrimitives.WriteUInt32LittleEndian(locator[4..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(locator[8..], (ulong)zip64Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(locator[16..], 1);
        _output.Write(locator);

        WriteEndOfCentralDirectory(
            entriesOnDisk: ushort.MaxValue,
            totalEntries: ushort.MaxValue,
            centralSize: uint.MaxValue,
            centralOffset: uint.MaxValue);
    }

    private void WriteEndOfCentralDirectory(
        ushort entriesOnDisk,
        ushort totalEntries,
        uint centralSize,
        uint centralOffset)
    {
        Span<byte> eocd = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[8..], entriesOnDisk);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[10..], totalEntries);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[12..], centralSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[16..], centralOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[20..], 0);
        _output.Write(eocd);
    }

    private static void WriteZip64Extra(
        Span<byte> destination,
        long uncompressedSize,
        long compressedSize,
        long? offset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination, 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(
            destination[2..],
            (ushort)(offset.HasValue ? 24 : 16));
        BinaryPrimitives.WriteInt64LittleEndian(destination[4..], uncompressedSize);
        BinaryPrimitives.WriteInt64LittleEndian(destination[12..], compressedSize);
        if (offset.HasValue)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination[20..], offset.Value);
        }
    }

    private static void WriteCentralZip64Extra(
        Span<byte> destination,
        CentralRecord record,
        bool includeSizes,
        bool includeOffset)
    {
        var payloadLength = (includeSizes ? 16 : 0) + (includeOffset ? 8 : 0);
        BinaryPrimitives.WriteUInt16LittleEndian(destination, 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..], (ushort)payloadLength);

        var cursor = 4;
        if (includeSizes)
        {
            BinaryPrimitives.WriteInt64LittleEndian(
                destination[cursor..],
                record.UncompressedSize);
            BinaryPrimitives.WriteInt64LittleEndian(
                destination[(cursor + 8)..],
                record.CompressedSize);
            cursor += 16;
        }

        if (includeOffset)
        {
            BinaryPrimitives.WriteInt64LittleEndian(
                destination[cursor..],
                record.LocalHeaderOffset);
        }
    }

    private static (ushort Time, ushort Date) ToDosTime(DateTime value)
    {
        var year = Math.Clamp(value.Year, 1980, 2107);
        var date = (ushort)(((year - 1980) << 9) | (value.Month << 5) | value.Day);
        var time = (ushort)((value.Hour << 11) | (value.Minute << 5) | (value.Second / 2));
        return (time, date);
    }

    private sealed record CentralRecord(
        byte[] NameBytes,
        ushort VersionNeeded,
        ushort Flags,
        ushort Method,
        ushort DosTime,
        ushort DosDate,
        uint Crc,
        long CompressedSize,
        long UncompressedSize,
        long LocalHeaderOffset,
        bool IsDirectory,
        bool ForceZip64);
}

internal sealed class CompressionProgressReporter
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(120);

    private readonly object _gate = new();
    private readonly IProgress<CompressionProgress>? _progress;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly long _totalBytes;
    private readonly string _outputPath;
    private TimeSpan _lastReportAt = TimeSpan.Zero;
    private long _lastProcessed = -1;

    public CompressionProgressReporter(
        IProgress<CompressionProgress>? progress,
        long totalBytes,
        string outputPath)
    {
        _progress = progress;
        _totalBytes = totalBytes;
        _outputPath = outputPath;
    }

    public void Report(
        long processedBytes,
        string currentFile,
        long currentFileProcessed,
        long currentFileTotal,
        bool force)
    {
        if (_progress is null)
        {
            return;
        }

        lock (_gate)
        {
            if (processedBytes < _lastProcessed)
            {
                processedBytes = _lastProcessed;
            }

            var now = _stopwatch.Elapsed;
            if (!force && now - _lastReportAt < MinimumInterval)
            {
                return;
            }

            _lastProcessed = processedBytes;
            _lastReportAt = now;
            _progress.Report(new CompressionProgress(
                processedBytes,
                _totalBytes,
                currentFile,
                currentFileProcessed,
                currentFileTotal,
                _outputPath));
        }
    }
}

internal struct Crc32
{
    private static readonly uint[] Table = CreateTable();

    private uint _value;

    public Crc32()
    {
        _value = 0xFFFFFFFFu;
    }

    public readonly uint Value => ~_value;

    public void Update(ReadOnlySpan<byte> data)
    {
        var value = _value;
        var table = Table;
        foreach (var item in data)
        {
            value = table[(value ^ item) & 0xFF] ^ (value >> 8);
        }

        _value = value;
    }

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0
                    ? 0xEDB88320u ^ (value >> 1)
                    : value >> 1;
            }

            table[index] = value;
        }

        return table;
    }
}
