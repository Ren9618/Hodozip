using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hodozip.Core;

namespace Hodozip.CompressionPerf;

/// <summary>
/// ZIP 圧縮のベンチマーク。同じコーパスを v0.7.4 と現行ビルドの両方で圧縮し、
/// リリース判定に使う (a) 小ファイル、(b) 混在、(c) 大ファイルのゲートを評価する。
/// コーパス生成と計測を分離しているため、ベースライン側でも同じ入力を使える。
/// </summary>
internal static class Program
{
    private const long MiB = 1024L * 1024L;
    private const int BlockSize = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Corpus[] Corpora =
    {
        new("a", "small-files", "2,000 small text-like files with Japanese names", "a-small-files"),
        new("b", "mixed-sizes", "1,000 small files plus 2 MiB and 12 MiB entries", "b-mixed-sizes"),
        new("c", "large-file", "one ~500 MiB file", "c-large-file"),
        new("d", "empty-only", "empty files and folders only", "d-empty-only"),
        new("e", "password-zip", "corpus (a) with AES-256 password (legacy path)", "a-small-files", "Benchmark-Passw0rd!"),
    };

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length >= 3 && string.Equals(args[0], "--compare", StringComparison.OrdinalIgnoreCase))
        {
            return await CompareAsync(args[1], args[2], FindOption(args, "--out"));
        }

        var root = FindOption(args, "--root") ?? FindDefaultCorpusRoot();
        if (HasFlag(args, "--generate"))
        {
            GenerateCorpora(root, HasFlag(args, "--force"), FindOption(args, "--only"));
            return 0;
        }

        return await RunAsync(root, args);
    }

    private static async Task<int> RunAsync(string root, string[] args)
    {
        var iterations = ParseInt(FindOption(args, "--iterations"), 3);
        var warmup = ParseInt(FindOption(args, "--warmup"), 1);
        var only = ParseOnly(FindOption(args, "--only"));
        var label = FindOption(args, "--label") ?? $"compression-{DateTime.Now:yyyyMMdd-HHmmss}";

        var selected = Corpora
            .Where(corpus => only.Count == 0 || only.Contains(corpus.Key))
            .ToList();
        if (selected.Count == 0)
        {
            Console.Error.WriteLine("--only に一致するコーパスがありません。");
            return 2;
        }

        foreach (var corpus in selected)
        {
            var source = Path.Combine(root, corpus.Directory);
            if (!Directory.Exists(source))
            {
                Console.Error.WriteLine(
                    $"コーパスがありません: {source}\n" +
                    "先に --generate を実行してください。");
                return 2;
            }
        }

        var workRoot = Path.Combine(root, "work");
        Directory.CreateDirectory(workRoot);

        Console.WriteLine(
            $"Hodozip compression benchmark: label={label}, iterations={iterations}, warmup={warmup}, " +
            $"cpus={Environment.ProcessorCount}");
        Console.WriteLine($"corpora: {root}");
        Console.WriteLine();

        var results = new List<CorpusResult>();
        foreach (var corpus in selected)
        {
            var source = Path.Combine(root, corpus.Directory);
            var archivePath = Path.Combine(workRoot, corpus.Key + ".zip");
            var options = new CompressionOptions
            {
                Format = ArchiveCreationFormat.Zip,
                Level = ArchiveCompressionLevel.Normal,
                Password = corpus.Password,
                Overwrite = true,
            };
            var compressor = new SharpCompressCompressor();

            Console.WriteLine($"=== ({corpus.Key}) {corpus.Name} ===");
            Console.WriteLine($"source: {source}");

            var elapsed = new List<double>();
            CompressionResult? lastResult = null;
            long sourceBytes = 0;
            for (var run = 0; run < warmup + iterations; run++)
            {
                DeleteFile(archivePath);
                GC.Collect();
                GC.WaitForPendingFinalizers();

                var stopwatch = Stopwatch.StartNew();
                var result = await compressor.CompressAsync(
                    new CompressionRequest(new[] { source }, archivePath, options));
                stopwatch.Stop();

                if (!result.Success)
                {
                    Console.Error.WriteLine(
                        $"FAILED ({corpus.Key}): {result.ErrorMessageKey}: {result.ErrorMessage}");
                    DeleteFile(archivePath);
                    return 1;
                }

                lastResult = result;
                sourceBytes = result.SourceBytes;

                if (corpus.Password is null)
                {
                    ValidateArchive(archivePath, result);
                }

                if (run >= warmup)
                {
                    elapsed.Add(stopwatch.Elapsed.TotalMilliseconds);
                    Console.WriteLine(
                        $"  run {run - warmup + 1}: {stopwatch.Elapsed.TotalMilliseconds:N0} ms, " +
                        $"{FormatBytes(result.OutputBytes)} output");
                }
                else
                {
                    Console.WriteLine($"  warmup: {stopwatch.Elapsed.TotalMilliseconds:N0} ms");
                }
            }

            DeleteFile(archivePath);

            var median = Median(elapsed);
            var entry = new CorpusResult
            {
                Key = corpus.Key,
                Name = corpus.Name,
                Description = corpus.Description,
                SourceBytes = sourceBytes,
                FileCount = lastResult?.FileCount ?? 0,
                DirectoryCount = lastResult?.DirectoryCount ?? 0,
                OutputBytes = lastResult?.OutputBytes ?? 0,
                Runs = iterations,
                ElapsedMilliseconds = elapsed,
                MedianMilliseconds = median,
                MibPerSecond = median <= 0 ? 0 : sourceBytes / (double)MiB / (median / 1000d),
                Success = true,
            };

            results.Add(entry);
            Console.WriteLine(
                $"  median: {median:N0} ms ({entry.MibPerSecond:N1} MiB/s, " +
                $"{entry.FileCount:N0} files, {FormatBytes(sourceBytes)} -> {FormatBytes(entry.OutputBytes)})");
            Console.WriteLine();
        }

        var report = new BenchmarkReport
        {
            Label = label,
            Timestamp = DateTimeOffset.Now,
            Machine = Environment.MachineName,
            Os = Environment.OSVersion.VersionString,
            ProcessorCount = Environment.ProcessorCount,
            CoreVersion = typeof(SharpCompressCompressor).Assembly.GetName().Version?.ToString() ?? "unknown",
            Iterations = iterations,
            Warmup = warmup,
            Corpora = results,
        };

        var reportPath = FindOption(args, "--out")
            ?? Path.Combine(
                FindRepositoryRoot(),
                "artifacts",
                "compression-perf",
                "results",
                label + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, JsonOptions));
        Console.WriteLine($"report: {reportPath}");
        return 0;
    }

    private static void GenerateCorpora(string root, bool force, string? onlyValue)
    {
        var only = ParseOnly(onlyValue);
        Directory.CreateDirectory(root);

        foreach (var corpus in Corpora)
        {
            if (corpus.Password is not null)
            {
                continue;
            }

            if (only.Count > 0 && !only.Contains(corpus.Key))
            {
                continue;
            }

            var directory = Path.Combine(root, corpus.Directory);
            if (Directory.Exists(directory))
            {
                if (!force)
                {
                    Console.WriteLine($"skip (exists): {directory}");
                    continue;
                }

                Directory.Delete(directory, recursive: true);
            }

            Console.WriteLine($"generating ({corpus.Key}) {corpus.Name} -> {directory}");
            switch (corpus.Key)
            {
                case "a":
                    GenerateSmallFiles(directory);
                    break;
                case "b":
                    GenerateMixedSizes(directory);
                    break;
                case "c":
                    GenerateLargeFile(directory);
                    break;
                case "d":
                    GenerateEmptyOnly(directory);
                    break;
            }
        }
    }

    private static void GenerateSmallFiles(string root)
    {
        for (var index = 0; index < 2_000; index++)
        {
            var directory = Path.Combine(root, $"group{index % 40:00}");
            Directory.CreateDirectory(directory);
            var name = index % 10 == 0
                ? $"資料_{index:0000}.txt"
                : $"file_{index:0000}.txt";
            var length = 1024 + (int)((index * 613L) % 32_768L);
            File.WriteAllBytes(
                Path.Combine(directory, name),
                CreateBlock(20261202 + index, length));
        }
    }

    private static void GenerateMixedSizes(string root)
    {
        var smallRoot = Path.Combine(root, "small");
        for (var index = 0; index < 1_000; index++)
        {
            var directory = Path.Combine(smallRoot, $"group{index % 20:00}");
            Directory.CreateDirectory(directory);
            var length = 2048 + (int)((index * 397L) % 14_336L);
            File.WriteAllBytes(
                Path.Combine(directory, $"small_{index:0000}.txt"),
                CreateBlock(424242 + index, length));
        }

        var mediumRoot = Path.Combine(root, "medium");
        Directory.CreateDirectory(mediumRoot);
        for (var index = 0; index < 20; index++)
        {
            WriteBlocks(
                Path.Combine(mediumRoot, $"medium_{index:00}.bin"),
                5150 + index * 101,
                2L * MiB);
        }

        var largeRoot = Path.Combine(root, "large");
        Directory.CreateDirectory(largeRoot);
        for (var index = 0; index < 4; index++)
        {
            WriteBlocks(
                Path.Combine(largeRoot, $"large_{index:00}.bin"),
                9001 + index * 211,
                12L * MiB);
        }
    }

    private static void GenerateLargeFile(string root)
    {
        Directory.CreateDirectory(root);
        WriteBlocks(Path.Combine(root, "large.bin"), 777_777, 500L * MiB);
    }

    private static void GenerateEmptyOnly(string root)
    {
        for (var index = 0; index < 30; index++)
        {
            var directory = Path.Combine(root, $"dir{index:00}");
            Directory.CreateDirectory(Path.Combine(directory, "sub0"));
            Directory.CreateDirectory(Path.Combine(directory, "sub1"));
        }

        for (var index = 0; index < 100; index++)
        {
            var path = Path.Combine(root, $"dir{index % 30:00}", $"empty_{index:000}.dat");
            File.WriteAllBytes(path, Array.Empty<byte>());
        }
    }

    /// <summary>
    /// 決定的な半圧縮可能データを作る。1/8 を乱雑バイト、残りを印字可能文字にして、
    /// 完全なゼロ列より現実の Deflate 負荷に近づける。
    /// </summary>
    private static byte[] CreateBlock(int seed, int length)
    {
        var data = new byte[length];
        var state = (uint)seed * 2_654_435_761u + 1u;
        for (var index = 0; index < length; index++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[index] = (index & 7) == 0
                ? (byte)state
                : (byte)(32 + (state & 63));
        }

        return data;
    }

    private static void WriteBlocks(string path, int seed, long length)
    {
        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            BlockSize,
            FileOptions.SequentialScan);
        long written = 0;
        var blockIndex = 0;
        while (written < length)
        {
            var size = (int)Math.Min(BlockSize, length - written);
            var block = CreateBlock(seed + blockIndex * 7919, size);
            stream.Write(block, 0, size);
            written += size;
            blockIndex++;
        }
    }

    private static void ValidateArchive(string path, CompressionResult result)
    {
        using var archive = ZipFile.OpenRead(path);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            total += entry.Length;
        }

        if (total != result.SourceBytes)
        {
            throw new InvalidOperationException(
                $"アーカイブ検証に失敗しました: 展開サイズ {total} != 入力 {result.SourceBytes}");
        }

        var expectedEntries = result.FileCount + result.DirectoryCount;
        if (archive.Entries.Count != expectedEntries)
        {
            throw new InvalidOperationException(
                $"アーカイブ検証に失敗しました: エントリ数 {archive.Entries.Count} != {expectedEntries}");
        }
    }

    private static async Task<int> CompareAsync(string baselinePath, string currentPath, string? outputPath)
    {
        var baseline = JsonSerializer.Deserialize<BenchmarkReport>(
            await File.ReadAllTextAsync(baselinePath),
            JsonOptions);
        var current = JsonSerializer.Deserialize<BenchmarkReport>(
            await File.ReadAllTextAsync(currentPath),
            JsonOptions);
        if (baseline is null || current is null)
        {
            Console.Error.WriteLine("レポートを読み込めませんでした。");
            return 1;
        }

        var builder = new StringBuilder();
        builder.AppendLine("# Hodozip compression benchmark comparison");
        builder.AppendLine();
        builder.AppendLine($"- baseline: {baseline.Label} ({baseline.Timestamp:yyyy-MM-dd HH:mm:ss}, core {baseline.CoreVersion})");
        builder.AppendLine($"- current: {current.Label} ({current.Timestamp:yyyy-MM-dd HH:mm:ss}, core {current.CoreVersion})");
        builder.AppendLine($"- machine: {current.Machine}, {current.ProcessorCount} logical processors");
        builder.AppendLine($"- runs: {baseline.Warmup} warmup + {baseline.Iterations} measured (median)");
        builder.AppendLine();
        builder.AppendLine("| Corpus | Baseline (ms) | Current (ms) | Speedup | Baseline MiB/s | Current MiB/s | Baseline output | Current output | Gate |");
        builder.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");

        var allPass = true;
        foreach (var baselineCorpus in baseline.Corpora)
        {
            var match = current.Corpora.FirstOrDefault(x => x.Key == baselineCorpus.Key);
            if (match is null)
            {
                builder.AppendLine($"| ({baselineCorpus.Key}) {baselineCorpus.Name} | - | - | - | - | - | - | - | MISSING |");
                allPass = false;
                continue;
            }

            var speedup = match.MedianMilliseconds <= 0
                ? 0
                : baselineCorpus.MedianMilliseconds / match.MedianMilliseconds;
            var gate = EvaluateGate(baselineCorpus, match, out var gateDetail);
            if (gateDetail.Length > 0)
            {
                allPass &= gate;
            }

            builder.AppendLine(
                $"| ({baselineCorpus.Key}) {baselineCorpus.Name} | " +
                $"{baselineCorpus.MedianMilliseconds:N0} | {match.MedianMilliseconds:N0} | " +
                $"{speedup:N2}x | {baselineCorpus.MibPerSecond:N1} | {match.MibPerSecond:N1} | " +
                $"{FormatBytes(baselineCorpus.OutputBytes)} | {FormatBytes(match.OutputBytes)} | {gateDetail} |");
        }

        builder.AppendLine();
        builder.AppendLine("## Gates");
        builder.AppendLine();
        foreach (var baselineCorpus in baseline.Corpora)
        {
            if (baselineCorpus.Key is not ("a" or "b" or "c"))
            {
                continue;
            }

            var match = current.Corpora.FirstOrDefault(x => x.Key == baselineCorpus.Key);
            if (match is null)
            {
                builder.AppendLine($"- ({baselineCorpus.Key}): FAIL (current report is missing this corpus)");
                continue;
            }

            var pass = EvaluateGate(baselineCorpus, match, out var detail);
            builder.AppendLine($"- ({baselineCorpus.Key}): {(pass ? "PASS" : "FAIL")} - {detail}");
        }

        builder.AppendLine();
        builder.AppendLine($"Overall: {(allPass ? "PASS" : "FAIL")}");
        builder.AppendLine();
        builder.AppendLine("Notes:");
        builder.AppendLine();
        builder.AppendLine("- Gate (a): current must be at least 1.50x faster than v0.7.4.");
        builder.AppendLine("- Gate (b): current must be faster than v0.7.4.");
        builder.AppendLine("- Gate (c): current must stay within +/-10% of v0.7.4.");
        builder.AppendLine("- Corpora (d) and (e) are reported for compatibility only and are not release gates.");

        var markdown = builder.ToString();
        Console.WriteLine(markdown);

        var path = outputPath
            ?? Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(currentPath)) ?? ".",
                $"comparison-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        await File.WriteAllTextAsync(path, markdown);
        Console.WriteLine($"comparison: {path}");
        return allPass ? 0 : 1;
    }

    private static bool EvaluateGate(CorpusResult baseline, CorpusResult current, out string detail)
    {
        switch (baseline.Key)
        {
            case "a":
            {
                var speedup = current.MedianMilliseconds <= 0
                    ? 0
                    : baseline.MedianMilliseconds / current.MedianMilliseconds;
                var pass = speedup >= 1.5;
                detail = $"{(pass ? "PASS" : "FAIL")} {speedup:N2}x (required >= 1.50x)";
                return pass;
            }

            case "b":
            {
                var speedup = current.MedianMilliseconds <= 0
                    ? 0
                    : baseline.MedianMilliseconds / current.MedianMilliseconds;
                var pass = current.MedianMilliseconds < baseline.MedianMilliseconds;
                detail = $"{(pass ? "PASS" : "FAIL")} {speedup:N2}x (required > 1.00x)";
                return pass;
            }

            case "c":
            {
                var delta = baseline.MedianMilliseconds <= 0
                    ? 0
                    : (current.MedianMilliseconds - baseline.MedianMilliseconds)
                        / baseline.MedianMilliseconds * 100d;
                var pass = Math.Abs(delta) <= 10d;
                detail = $"{(pass ? "PASS" : "FAIL")} {delta:+0.0;-0.0;0.0}% (allowed +/-10%)";
                return pass;
            }

            default:
                detail = "info";
                return true;
        }
    }

    private static HashSet<string> ParseOnly(string? value)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            result.Add(item);
        }

        return result;
    }

    private static string FindDefaultCorpusRoot()
    {
        return Path.Combine(FindRepositoryRoot(), "artifacts", "compression-perf", "corpora");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Hodozip.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return Directory.GetCurrentDirectory();
    }

    private static bool HasFlag(string[] args, string name)
    {
        return args.Any(arg => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindOption(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static int ParseInt(string? value, int fallback)
    {
        return int.TryParse(value, out var parsed) && parsed >= 0 ? parsed : fallback;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(x => x).ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2
            : sorted[middle];
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KiB", "MiB", "GiB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:N1} {units[unit]}";
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ベンチマーク用の後片付け失敗は無視する。
        }
    }

    private sealed record Corpus(
        string Key,
        string Name,
        string Description,
        string Directory,
        string? Password = null);

    private sealed class BenchmarkReport
    {
        public string Label { get; set; } = string.Empty;

        public DateTimeOffset Timestamp { get; set; }

        public string Machine { get; set; } = string.Empty;

        public string Os { get; set; } = string.Empty;

        public int ProcessorCount { get; set; }

        public string CoreVersion { get; set; } = string.Empty;

        public int Iterations { get; set; }

        public int Warmup { get; set; }

        public List<CorpusResult> Corpora { get; set; } = new();
    }

    private sealed class CorpusResult
    {
        public string Key { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public long SourceBytes { get; set; }

        public int FileCount { get; set; }

        public int DirectoryCount { get; set; }

        public long OutputBytes { get; set; }

        public int Runs { get; set; }

        public List<double> ElapsedMilliseconds { get; set; } = new();

        public double MedianMilliseconds { get; set; }

        public double MibPerSecond { get; set; }

        public bool Success { get; set; }
    }
}
