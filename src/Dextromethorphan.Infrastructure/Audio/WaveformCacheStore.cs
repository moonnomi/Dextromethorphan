using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Infrastructure.Audio;

/// <summary>
/// Versioned SHA-256 binary cache for normalized PCM seek-bar peak envelopes
/// with bounded in-memory LRU, corrupt-entry recovery, and bounded disk usage.
/// </summary>
public sealed class WaveformCacheStore
{
    public const int BinaryVersion = 1;
    private const uint BinaryMagic = 0x46575844; // "DXWF"
    private const int HeaderSizeBytes = 12;
    private const int DefaultMemoryCapacity = 32;
    private const long DefaultMaxDiskBytes = 64L * 1024 * 1024;
    private const int DefaultMaxDiskFiles = 4096;

    private readonly string _cacheDirectory;
    private readonly int _memoryCapacity;
    private readonly long _maxDiskBytes;
    private readonly int _maxDiskFiles;
    private readonly object _memoryGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, float[] Peaks)>> _memoryMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, float[] Peaks)> _memoryLru = new();
    private int _writesSincePrune;

    public WaveformCacheStore(
        AppPaths paths,
        int memoryCapacity = DefaultMemoryCapacity,
        long maxDiskBytes = DefaultMaxDiskBytes,
        int maxDiskFiles = DefaultMaxDiskFiles)
        : this(paths?.WaveformCache ?? throw new ArgumentNullException(nameof(paths)), memoryCapacity, maxDiskBytes, maxDiskFiles)
    {
    }

    public WaveformCacheStore(
        string cacheDirectory,
        int memoryCapacity = DefaultMemoryCapacity,
        long maxDiskBytes = DefaultMaxDiskBytes,
        int maxDiskFiles = DefaultMaxDiskFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _memoryCapacity = Math.Max(1, memoryCapacity);
        _maxDiskBytes = Math.Max(4096, maxDiskBytes);
        _maxDiskFiles = Math.Max(1, maxDiskFiles);
    }

    public string CacheDirectory => _cacheDirectory;

    public static string ComputeCacheKey(
        Track track,
        long fileLength,
        long lastWriteTimeUtcTicks,
        int barCount)
    {
        ArgumentNullException.ThrowIfNull(track);
        var normalizedPath = Path.GetFullPath(track.EffectiveMediaPath).ToUpperInvariant();
        var segmentEndTicks = track.SegmentEnd?.Ticks ?? -1L;
        var descriptor = $"v{BinaryVersion}|{normalizedPath}|{fileLength}|{lastWriteTimeUtcTicks}|{track.SegmentStart.Ticks}|{segmentEndTicks}|{barCount}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(descriptor));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public string GetCacheFilePath(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        return Path.Combine(_cacheDirectory, cacheKey + ".dxwf");
    }

    public bool TryGet(string cacheKey, int expectedBarCount, out float[] peaks)
    {
        lock (_memoryGate)
        {
            if (_memoryMap.TryGetValue(cacheKey, out var node))
            {
                if (node.Value.Peaks.Length == expectedBarCount)
                {
                    _memoryLru.Remove(node);
                    _memoryLru.AddFirst(node);
                    peaks = node.Value.Peaks;
                    return true;
                }

                _memoryLru.Remove(node);
                _memoryMap.Remove(cacheKey);
            }
        }

        var path = GetCacheFilePath(cacheKey);
        if (!File.Exists(path))
        {
            peaks = [];
            return false;
        }

        if (TryReadBinary(path, expectedBarCount, out var diskPeaks))
        {
            TouchMemoryCache(cacheKey, diskPeaks);
            TryTouchFileTimestamp(path);
            peaks = diskPeaks;
            return true;
        }

        TryDeleteFile(path);
        peaks = [];
        return false;
    }

    public void Save(string cacheKey, float[] peaks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentNullException.ThrowIfNull(peaks);
        if (peaks.Length == 0) return;

        var copy = new float[peaks.Length];
        for (var i = 0; i < peaks.Length; i++)
        {
            var v = peaks[i];
            copy[i] = float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0f;
        }

        TouchMemoryCache(cacheKey, copy);

        Directory.CreateDirectory(_cacheDirectory);
        var path = GetCacheFilePath(cacheKey);
        var tempPath = Path.Combine(_cacheDirectory, $".{cacheKey}.{Guid.NewGuid():N}.tmp");
        try
        {
            WriteBinary(tempPath, copy);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        if (Interlocked.Increment(ref _writesSincePrune) % 8 == 0
            || CountCachedFilesFast() > _maxDiskFiles)
        {
            PruneOldEntries();
        }
    }

    public void Clear()
    {
        lock (_memoryGate)
        {
            _memoryLru.Clear();
            _memoryMap.Clear();
        }

        if (!Directory.Exists(_cacheDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(_cacheDirectory, "*.dxwf"))
            TryDeleteFile(file);
        foreach (var tmp in Directory.EnumerateFiles(_cacheDirectory, "*.tmp"))
            TryDeleteFile(tmp);
    }

    public int CachedMemoryEntryCount
    {
        get
        {
            lock (_memoryGate) return _memoryMap.Count;
        }
    }

    internal void PruneOldEntries()
    {
        if (!Directory.Exists(_cacheDirectory)) return;

        List<(string Path, long Length, DateTime LastWriteUtc)> entries;
        try
        {
            entries = Directory.EnumerateFiles(_cacheDirectory, "*.dxwf")
                .Select(p => new FileInfo(p))
                .Where(info => info.Exists)
                .Select(info => (Path: info.FullName, Length: info.Length, LastWriteUtc: info.LastWriteTimeUtc))
                .OrderByDescending(entry => entry.LastWriteUtc)
                .ToList();
        }
        catch
        {
            return;
        }

        long totalBytes = 0;
        var kept = 0;
        foreach (var entry in entries)
        {
            if (kept >= _maxDiskFiles || totalBytes + entry.Length > _maxDiskBytes)
            {
                TryDeleteFile(entry.Path);
            }
            else
            {
                kept++;
                totalBytes += entry.Length;
            }
        }
    }

    private int CountCachedFilesFast()
    {
        try
        {
            return Directory.Exists(_cacheDirectory)
                ? Directory.EnumerateFiles(_cacheDirectory, "*.dxwf").Count()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void TouchMemoryCache(string cacheKey, float[] peaks)
    {
        lock (_memoryGate)
        {
            if (_memoryMap.TryGetValue(cacheKey, out var existing))
            {
                existing.Value = (cacheKey, peaks);
                _memoryLru.Remove(existing);
                _memoryLru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(string Key, float[] Peaks)>((cacheKey, peaks));
            _memoryLru.AddFirst(node);
            _memoryMap[cacheKey] = node;

            while (_memoryMap.Count > _memoryCapacity && _memoryLru.Last is { } oldest)
            {
                _memoryMap.Remove(oldest.Value.Key);
                _memoryLru.RemoveLast();
            }
        }
    }

    private static bool TryReadBinary(string path, int expectedBarCount, out float[] peaks)
    {
        peaks = [];
        try
        {
            var bytes = File.ReadAllBytes(path);
            var expectedBytes = HeaderSizeBytes + expectedBarCount * sizeof(float);
            if (bytes.Length != expectedBytes) return false;

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
            var version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4));
            var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
            if (magic != BinaryMagic || version != BinaryVersion || count != expectedBarCount)
                return false;

            var parsed = new float[count];
            var offset = HeaderSizeBytes;
            for (var i = 0; i < count; i++)
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset, 4));
                offset += 4;
                if (!float.IsFinite(value) || value < 0f || value > 1.001f)
                    return false;
                parsed[i] = Math.Clamp(value, 0f, 1f);
            }

            peaks = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteBinary(string path, float[] peaks)
    {
        var bytes = new byte[HeaderSizeBytes + peaks.Length * sizeof(float)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), BinaryMagic);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), BinaryVersion);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), peaks.Length);

        var offset = HeaderSizeBytes;
        for (var i = 0; i < peaks.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, 4), peaks[i]);
            offset += 4;
        }

        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.WriteThrough);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static void TryTouchFileTimestamp(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
