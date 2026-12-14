using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace YooAsset.Editor
{
    /// <summary>
    /// 只由相对路径与原始输入字节计算 bundle 名称；不读取构建产物、时间戳或机器绝对路径。
    /// </summary>
    internal static class SourceBundleHash
    {
        /// <summary>v1 格式标识；其后每条记录为 pathLength32LE、UTF8 path、length64LE、原始内容。</summary>
        private static readonly byte[] s_Format = Encoding.UTF8.GetBytes("GameMain.SourceBundleHash\0v1\0");
        /// <summary>路径使用无 BOM、严格 UTF8。</summary>
        private static readonly Encoding s_Utf8 = new UTF8Encoding(false, true);

        /// <summary>计算非空源集合的 SHA256；同路径同内容去重，同路径不同内容拒绝。可选传入本机元数据缓存避免重复读盘。</summary>
        internal static string Compute(IEnumerable<Source> sources, Cache cache = null)
        {
            if (sources == null)
                throw new ArgumentException("sources must contain at least one source record.", nameof(sources));

            var sorted = new SortedDictionary<string, Source>(StringComparer.Ordinal);
            foreach (Source source in sources)
            {
                if (source == null)
                    throw new ArgumentException("sources must not contain null records.", nameof(sources));
                if (sorted.TryGetValue(source.RelativePath, out Source previous))
                {
                    if (!HaveSameContent(previous, source))
                        throw new InvalidOperationException("Conflicting source content for relative path: " + source.RelativePath);
                }
                else
                    sorted.Add(source.RelativePath, source);
            }
            if (sorted.Count == 0)
                throw new ArgumentException("sources must contain at least one source record; AB hash fallback is forbidden.", nameof(sources));

            return cache != null
                ? cache.ComputeOrGet(sorted.Values, ComputeUncached)
                : ComputeUncached(sorted.Values);
        }

        /// <summary>建立旧 bundle 名到源哈希文件名的映射；不同 bundle 不允许覆盖同一目标文件。</summary>
        internal static Dictionary<string, string> CreateBundleNames(IDictionary<string, IEnumerable<Source>> bundles, Cache cache = null)
        {
            if (bundles == null || bundles.Count == 0)
                throw new ArgumentException("bundles must contain at least one bundle with source inputs.", nameof(bundles));
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var bundle in bundles)
            {
                if (string.IsNullOrWhiteSpace(bundle.Key))
                    throw new ArgumentException("bundles contains an empty bundle name.", nameof(bundles));
                string target = Compute(bundle.Value, cache) + ".bundle";
                if (owners.TryGetValue(target, out string owner))
                    throw new InvalidOperationException($"Source hash target conflict: '{owner}' and '{bundle.Key}' both require '{target}'. Distinct bundle identities cannot share an output file.");
                owners.Add(target, bundle.Key);
                names.Add(bundle.Key, target);
            }
            return names;
        }

        /// <summary>统一 slash，保留大小写，并拒绝非规范相对路径，避免机器路径进入哈希。</summary>
        internal static string NormalizePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new ArgumentException("relativePath must be a nonempty relative file path.", nameof(relativePath));
            string path = relativePath.Replace('\\', '/');
            if (path.StartsWith("/", StringComparison.Ordinal) || path.IndexOf(':') >= 0)
                throw new ArgumentException("relativePath must not be absolute: " + relativePath, nameof(relativePath));
            foreach (string segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == "..")
                    throw new ArgumentException("relativePath must not contain empty, '.' or '..' segments: " + relativePath, nameof(relativePath));
            }
            return path;
        }

        /// <summary>按已去重、已按 Ordinal 排好序的源集合流式计算 v1 SHA256。</summary>
        private static string ComputeUncached(IReadOnlyCollection<Source> sortedSources)
        {
            using (SHA256 hash = SHA256.Create())
            using (var output = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            using (var writer = new BinaryWriter(output, s_Utf8, true))
            {
                writer.Write(s_Format);
                foreach (Source source in sortedSources)
                {
                    byte[] path = s_Utf8.GetBytes(source.RelativePath);
                    using (Stream input = source.OpenRead())
                    {
                        writer.Write(path.Length);
                        writer.Write(path);
                        writer.Write(input.Length);
                        writer.Flush();
                        input.CopyTo(output);
                    }
                }
                output.FlushFinalBlock();
                return BitConverter.ToString(hash.Hash).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        /// <summary>同一输入直接去重；不同输入仍比较原始字节，不依赖 mtime 或哈希碰撞。</summary>
        private static bool HaveSameContent(Source left, Source right)
        {
            if (left.SharesInputWith(right))
                return true;

            using (Stream first = left.OpenRead())
            using (Stream second = right.OpenRead())
            {
                if (first.Length != second.Length)
                    return false;
                var a = new byte[8192];
                var b = new byte[8192];
                int count;
                while ((count = first.Read(a, 0, a.Length)) != 0)
                {
                    int received = 0;
                    while (received < count)
                    {
                        int read = second.Read(b, received, count - received);
                        if (read == 0)
                            return false;
                        received += read;
                    }
                    for (int index = 0; index < count; index++)
                    {
                        if (a[index] != b[index])
                            return false;
                    }
                }
                return second.ReadByte() == -1;
            }
        }

        /// <summary>一条源输入；filePath 与 bytes 二选一，bytes 支持内置资源的虚拟 metadata。</summary>
        internal sealed class Source
        {
            /// <summary>原始文件路径，仅用于 IO，不参与哈希。</summary>
            private readonly string m_FilePath;
            /// <summary>内存输入，在 Compute 完成前由调用方保证不修改。</summary>
            private readonly byte[] m_Bytes;
            /// <summary>稳定的相对路径。</summary>
            private readonly string m_RelativePath;
            /// <summary>磁盘文件实际打开读取次数（供缓存命中零读盘验证）。</summary>
            private int m_FileOpenCount;

            /// <summary>规范化后的源相对路径。</summary>
            internal string RelativePath
            {
                get { return m_RelativePath; }
            }

            /// <summary>原始文件路径（内存输入时为 null）。</summary>
            internal string FilePath
            {
                get { return m_FilePath; }
            }

            /// <summary>内存输入字节（文件输入时为 null）。</summary>
            internal byte[] Bytes
            {
                get { return m_Bytes; }
            }

            /// <summary>当前实例已打开底层磁盘文件流的次数。</summary>
            internal int FileOpenCount
            {
                get { return m_FileOpenCount; }
            }

            /// <summary>建立文件或内存记录；空文件合法，缺文件以及缺/双输入明确失败。</summary>
            internal Source(string relativePath, string filePath = null, byte[] bytes = null)
            {
                m_RelativePath = NormalizePath(relativePath);
                if ((filePath == null) == (bytes == null))
                    throw new ArgumentException("Exactly one of filePath or bytes is required for source: " + m_RelativePath);
                if (filePath != null && !File.Exists(filePath))
                    throw new FileNotFoundException("Required source file is missing: " + m_RelativePath, filePath);
                m_FilePath = filePath;
                m_Bytes = bytes;
            }

            /// <summary>计算期间输入保持不变；相同文件或内存实例无需重复读取比较。</summary>
            internal bool SharesInputWith(Source other)
            {
                return ReferenceEquals(this, other)
                    || (m_Bytes != null && ReferenceEquals(m_Bytes, other.m_Bytes))
                    || (m_FilePath != null && string.Equals(m_FilePath, other.m_FilePath, StringComparison.Ordinal));
            }

            /// <summary>调用方拥有返回流，文件 IO 失败原样传播。</summary>
            internal Stream OpenRead()
            {
                if (m_Bytes != null)
                    return new MemoryStream(m_Bytes, false);
                m_FileOpenCount++;
                return new FileStream(m_FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        }

        /// <summary>
        /// 本机增量免重读缓存（只存 Library，不改变 v1 哈希定义）：
        /// <para>安全边界：</para>
        /// <para>1. 磁盘文件同时核对规范绝对路径、字节长度、CreationTimeUtc.Ticks、LastWriteTimeUtc.Ticks，符号链接/离线文件直接绕过缓存；</para>
        /// <para>2. 内存输入（如内置资源 virtual-meta）核对字节长度与完整 SHA-256；</para>
        /// <para>3. 竞态时间窗保护（3 秒，覆盖 NTFS/POSIX/FAT32 精度）：刚被修改或未来时间戳的文件绝不命中、也不提前落缓存；</para>
        /// <para>4. 读取前后双检文件指纹（防读盘期间并发写入造成脏缓存）；</para>
        /// <para>5. 磁盘文件带固定魔数与整包 SHA-256 校验，损坏/截断自动丢弃重算，写盘走临时文件原子替换。</para>
        /// </summary>
        internal sealed class Cache
        {
            /// <summary>缓存文件固定 32 字节魔数头。</summary>
            private static readonly byte[] s_Magic = Encoding.UTF8.GetBytes("GameMain.SourceBundleHashCache\0\x01");
            /// <summary>文件系统时间戳竞态保护窗口（3 秒，严格大于 FAT32 的 2 秒与 POSIX 的 1 秒粒度）。</summary>
            internal static readonly long RacyWindowTicks = TimeSpan.FromSeconds(3).Ticks;
            /// <summary>最大保留 bundle 条目数，超出时按最近访问时间淘汰最旧项。</summary>
            private const int MaxEntries = 16384;
            /// <summary>缓存文件最大允许读取字节数（64 MiB），防止异常文件耗尽内存。</summary>
            private const long MaxCacheFileBytes = 64L * 1024L * 1024L;
            /// <summary>单个内存源允许进入混合缓存的最大字节数（1 MiB；virtual-meta 通常仅数百字节）。</summary>
            private const int MaxCachedMemorySourceBytes = 1024 * 1024;
            /// <summary>单条缓存允许的最大源输入项数。</summary>
            private const int MaxStampsPerEntry = 65536;
            /// <summary>SHA-256 摘要字节数。</summary>
            private const int Sha256ByteLength = 32;
            /// <summary>SHA-256 十六进制字符串长度。</summary>
            private const int Sha256HexLength = 64;

            private readonly Dictionary<string, Entry> m_Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            private readonly Func<DateTime> m_UtcNow;
            private int m_Hits;
            private int m_Misses;
            private int m_RacySkips;
            private bool m_IsDirty;

            /// <summary>本轮缓存命中次数（零磁盘文件流读取）。</summary>
            internal int Hits
            {
                get { return m_Hits; }
            }

            /// <summary>本轮实际重算次数。</summary>
            internal int Misses
            {
                get { return m_Misses; }
            }

            /// <summary>因处于竞态时间窗、并发改动、符号链接或纯内存输入而跳过落缓存的次数。</summary>
            internal int RacySkips
            {
                get { return m_RacySkips; }
            }

            /// <summary>当前内存中的有效缓存条目数。</summary>
            internal int EntryCount
            {
                get { return m_Entries.Count; }
            }

            /// <summary>内存条目自加载或上次保存以来是否发生变更。</summary>
            internal bool IsDirty
            {
                get { return m_IsDirty; }
            }

            /// <summary>创建空缓存；utcNow 仅供测试注入确定性时钟，生产传 null 使用 DateTime.UtcNow。</summary>
            internal Cache(Func<DateTime> utcNow = null)
            {
                m_UtcNow = utcNow ?? (() => DateTime.UtcNow);
            }

            /// <summary>从磁盘加载缓存；文件不存在返回空缓存，文件损坏/版本不符时告警并回退空缓存（绝不阻断或污染构建）。</summary>
            internal static Cache LoadOrCreate(string cacheFilePath, Action<string> onWarning = null, Func<DateTime> utcNow = null)
            {
                var cache = new Cache(utcNow);
                if (string.IsNullOrWhiteSpace(cacheFilePath) || !File.Exists(cacheFilePath))
                    return cache;

                try
                {
                    var info = new FileInfo(cacheFilePath);
                    if (info.Length < s_Magic.Length + Sha256ByteLength || info.Length > MaxCacheFileBytes)
                        throw new InvalidDataException($"Cache file size {info.Length} is out of valid bounds.");

                    byte[] allBytes = File.ReadAllBytes(cacheFilePath);
                    for (int i = 0; i < s_Magic.Length; i++)
                    {
                        if (allBytes[i] != s_Magic[i])
                            throw new InvalidDataException("Cache file magic header mismatch.");
                    }

                    int payloadOffset = s_Magic.Length + Sha256ByteLength;
                    int payloadLength = allBytes.Length - payloadOffset;
                    byte[] actualHash;
                    using (SHA256 sha = SHA256.Create())
                    {
                        actualHash = sha.ComputeHash(allBytes, payloadOffset, payloadLength);
                    }
                    for (int i = 0; i < Sha256ByteLength; i++)
                    {
                        if (actualHash[i] != allBytes[s_Magic.Length + i])
                            throw new InvalidDataException("Cache file SHA-256 integrity check failed.");
                    }

                    cache.DeserializeEntries(allBytes, payloadOffset, payloadLength);
                }
                catch (Exception ex)
                {
                    cache.m_Entries.Clear();
                    cache.m_IsDirty = true;
                    onWarning?.Invoke($"[SourceBundleHash] Discarded invalid cache '{cacheFilePath}' and will rebuild from raw sources: {ex.Message}");
                }
                return cache;
            }

            /// <summary>删除磁盘上的缓存文件（配合 ClearBuildCacheFiles 使用）。</summary>
            internal static void DeleteFile(string cacheFilePath)
            {
                if (!string.IsNullOrWhiteSpace(cacheFilePath) && File.Exists(cacheFilePath))
                    File.Delete(cacheFilePath);
            }

            /// <summary>尝试将变更原子写回磁盘；IO 异常仅告警，不中断已完成哈希定稿的构建。</summary>
            internal bool TrySave(string cacheFilePath, Action<string> onWarning = null)
            {
                try
                {
                    Save(cacheFilePath);
                    return true;
                }
                catch (Exception ex)
                {
                    onWarning?.Invoke($"[SourceBundleHash] Failed to persist cache '{cacheFilePath}': {ex.Message}");
                    return false;
                }
            }

            /// <summary>将缓存带整包 SHA-256 校验和经临时文件原子写入磁盘。</summary>
            internal void Save(string cacheFilePath)
            {
                if (string.IsNullOrWhiteSpace(cacheFilePath))
                    throw new ArgumentException("cacheFilePath must be a nonempty file path.", nameof(cacheFilePath));
                if (!m_IsDirty && File.Exists(cacheFilePath))
                    return;

                PruneIfNeeded();
                byte[] payload = SerializePayload();
                byte[] payloadHash;
                using (SHA256 sha = SHA256.Create())
                {
                    payloadHash = sha.ComputeHash(payload);
                }

                string directory = Path.GetDirectoryName(Path.GetFullPath(cacheFilePath));
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string tempPath = cacheFilePath + ".tmp." + Guid.NewGuid().ToString("N");
                try
                {
                    using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(s_Magic, 0, s_Magic.Length);
                        fs.Write(payloadHash, 0, payloadHash.Length);
                        fs.Write(payload, 0, payload.Length);
                        fs.Flush(true);
                    }
                    File.Copy(tempPath, cacheFilePath, true);
                    m_IsDirty = false;
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { /* 临时文件清理失败不掩盖主流程 */ }
                    }
                }
            }

            /// <summary>清空内存全部缓存项。</summary>
            internal void Clear()
            {
                if (m_Entries.Count > 0)
                {
                    m_Entries.Clear();
                    m_IsDirty = true;
                }
            }

            /// <summary>核对有序源集合指纹：全部稳定匹配时直接返回缓存摘要，否则流式重算并在安全条件下更新缓存。</summary>
            internal string ComputeOrGet(IReadOnlyCollection<Source> sortedSources, Func<IReadOnlyCollection<Source>, string> computeUncached)
            {
                long computeStartTicks = m_UtcNow().ToUniversalTime().Ticks;
                if (!TryCaptureStamps(sortedSources, out string setKey, out InputStamp[] beforeStamps))
                {
                    m_Misses++;
                    m_RacySkips++;
                    if (setKey != null && m_Entries.Remove(setKey))
                        m_IsDirty = true;
                    return computeUncached(sortedSources);
                }

                bool beforeStable = IsOutsideRacyWindow(beforeStamps, computeStartTicks);
                if (beforeStable
                    && m_Entries.TryGetValue(setKey, out Entry cached)
                    && AreAllStampsMatching(cached.Stamps, beforeStamps))
                {
                    cached.LastAccessUtcTicks = computeStartTicks;
                    m_Hits++;
                    return cached.Digest;
                }

                m_Misses++;
                if (m_Entries.Remove(setKey))
                    m_IsDirty = true;

                string digest = computeUncached(sortedSources);

                // 读后复核文件元数据：若读盘期间文件被并发修改，或文件仍处于 3 秒竞态保护窗内，绝不写入缓存。
                if (!beforeStable
                    || !TryCaptureStamps(sortedSources, out string afterKey, out InputStamp[] afterStamps)
                    || !string.Equals(setKey, afterKey, StringComparison.Ordinal)
                    || !AreAllStampsMatching(beforeStamps, afterStamps)
                    || !IsOutsideRacyWindow(afterStamps, computeStartTicks))
                {
                    m_RacySkips++;
                    return digest;
                }

                m_Entries[setKey] = new Entry(digest, computeStartTicks, afterStamps);
                m_IsDirty = true;
                return digest;
            }

            private static bool TryCaptureStamps(IReadOnlyCollection<Source> sortedSources, out string setKey, out InputStamp[] stamps)
            {
                setKey = ComputeSetKey(sortedSources);
                stamps = new InputStamp[sortedSources.Count];
                bool hasDiskFile = false;
                int index = 0;
                foreach (Source source in sortedSources)
                {
                    if (source.FilePath != null)
                    {
                        hasDiskFile = true;
                        if (!TryCaptureFileStamp(source.RelativePath, source.FilePath, out stamps[index]))
                            return false;
                    }
                    else
                    {
                        if (!TryCaptureMemoryStamp(source.RelativePath, source.Bytes, out stamps[index]))
                            return false;
                    }
                    index++;
                }

                // 纯内存输入做缓存校验本身就需要哈希全部内存字节，无磁盘 IO 可省，直接走无缓存计算。
                return hasDiskFile;
            }

            private static bool TryCaptureFileStamp(string relativePath, string filePath, out InputStamp stamp)
            {
                stamp = default;
                string fullPath = Path.GetFullPath(filePath);
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                    return false;

                const FileAttributes unsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Offline;
                if ((info.Attributes & unsafeAttributes) != 0)
                    return false;

                long length = info.Length;
                long creationTicks = info.CreationTimeUtc.Ticks;
                long lastWriteTicks = info.LastWriteTimeUtc.Ticks;
                if (length < 0 || creationTicks <= 0 || lastWriteTicks <= 0)
                    return false;

                stamp = InputStamp.ForFile(relativePath, fullPath, length, creationTicks, lastWriteTicks);
                return true;
            }

            private static bool TryCaptureMemoryStamp(string relativePath, byte[] bytes, out InputStamp stamp)
            {
                stamp = default;
                if (bytes == null || bytes.Length > MaxCachedMemorySourceBytes)
                    return false;

                byte[] digest;
                using (SHA256 sha = SHA256.Create())
                {
                    digest = sha.ComputeHash(bytes);
                }
                stamp = InputStamp.ForMemory(relativePath, bytes.Length, digest);
                return true;
            }

            private static string ComputeSetKey(IReadOnlyCollection<Source> sortedSources)
            {
                using (SHA256 sha = SHA256.Create())
                using (var output = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
                using (var writer = new BinaryWriter(output, s_Utf8, true))
                {
                    writer.Write(sortedSources.Count);
                    foreach (Source source in sortedSources)
                    {
                        byte[] pathBytes = s_Utf8.GetBytes(source.RelativePath);
                        writer.Write(pathBytes.Length);
                        writer.Write(pathBytes);
                    }
                    writer.Flush();
                    output.FlushFinalBlock();
                    return BitConverter.ToString(sha.Hash).Replace("-", string.Empty).ToLowerInvariant();
                }
            }

            private static bool AreAllStampsMatching(InputStamp[] left, InputStamp[] right)
            {
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                for (int i = 0; i < left.Length; i++)
                {
                    if (!left[i].Matches(right[i]))
                        return false;
                }
                return true;
            }

            private static bool IsOutsideRacyWindow(InputStamp[] stamps, long nowUtcTicks)
            {
                long safeCutoff = nowUtcTicks - RacyWindowTicks;
                for (int i = 0; i < stamps.Length; i++)
                {
                    if (stamps[i].IsMemory)
                        continue;
                    if (stamps[i].LastWriteUtcTicks > safeCutoff || stamps[i].CreationUtcTicks > safeCutoff)
                        return false;
                }
                return true;
            }

            private void PruneIfNeeded()
            {
                if (m_Entries.Count <= MaxEntries)
                    return;

                List<KeyValuePair<string, Entry>> ordered = m_Entries
                    .OrderByDescending(pair => pair.Value.LastAccessUtcTicks)
                    .Take(MaxEntries)
                    .ToList();
                m_Entries.Clear();
                foreach (KeyValuePair<string, Entry> pair in ordered)
                    m_Entries.Add(pair.Key, pair.Value);
                m_IsDirty = true;
            }

            private byte[] SerializePayload()
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, s_Utf8, true))
                {
                    writer.Write(m_Entries.Count);
                    foreach (KeyValuePair<string, Entry> pair in m_Entries.OrderBy(item => item.Key, StringComparer.Ordinal))
                    {
                        Entry entry = pair.Value;
                        writer.Write(pair.Key);
                        writer.Write(entry.Digest);
                        writer.Write(entry.LastAccessUtcTicks);
                        writer.Write(entry.Stamps.Length);
                        for (int i = 0; i < entry.Stamps.Length; i++)
                        {
                            InputStamp stamp = entry.Stamps[i];
                            writer.Write(stamp.RelativePath);
                            writer.Write(stamp.IsMemory);
                            writer.Write(stamp.Length);
                            if (stamp.IsMemory)
                            {
                                writer.Write(stamp.MemorySha256);
                            }
                            else
                            {
                                writer.Write(stamp.FullPath);
                                writer.Write(stamp.CreationUtcTicks);
                                writer.Write(stamp.LastWriteUtcTicks);
                            }
                        }
                    }
                    writer.Flush();
                    return stream.ToArray();
                }
            }

            private void DeserializeEntries(byte[] buffer, int offset, int count)
            {
                using (var stream = new MemoryStream(buffer, offset, count, false))
                using (var reader = new BinaryReader(stream, s_Utf8, true))
                {
                    int entryCount = reader.ReadInt32();
                    if (entryCount < 0 || entryCount > MaxEntries)
                        throw new InvalidDataException($"Invalid cache entry count: {entryCount}.");

                    for (int i = 0; i < entryCount; i++)
                    {
                        string setKey = reader.ReadString();
                        string digest = reader.ReadString();
                        if (!IsValidSha256Hex(setKey) || !IsValidSha256Hex(digest))
                            throw new InvalidDataException("Invalid hex digest in cache entry.");
                        if (m_Entries.ContainsKey(setKey))
                            throw new InvalidDataException("Duplicate setKey in cache payload.");

                        long lastAccessTicks = reader.ReadInt64();
                        int stampCount = reader.ReadInt32();
                        if (stampCount <= 0 || stampCount > MaxStampsPerEntry)
                            throw new InvalidDataException($"Invalid stamp count: {stampCount}.");

                        var stamps = new InputStamp[stampCount];
                        bool hasDiskFile = false;
                        string previousRelativePath = null;
                        for (int j = 0; j < stampCount; j++)
                        {
                            string relativePath = NormalizePath(reader.ReadString());
                            if (previousRelativePath != null && string.CompareOrdinal(previousRelativePath, relativePath) >= 0)
                                throw new InvalidDataException("Cache stamps must be strictly sorted by RelativePath.");
                            previousRelativePath = relativePath;

                            bool isMemory = reader.ReadBoolean();
                            long length = reader.ReadInt64();
                            if (length < 0)
                                throw new InvalidDataException("Negative input length in cache stamp.");

                            if (isMemory)
                            {
                                if (length > MaxCachedMemorySourceBytes)
                                    throw new InvalidDataException("Cached memory stamp exceeds byte limit.");
                                byte[] memoryHash = reader.ReadBytes(Sha256ByteLength);
                                if (memoryHash.Length != Sha256ByteLength)
                                    throw new EndOfStreamException("Truncated memory SHA-256 in cache stamp.");
                                stamps[j] = InputStamp.ForMemory(relativePath, length, memoryHash);
                            }
                            else
                            {
                                hasDiskFile = true;
                                string fullPath = reader.ReadString();
                                long creationTicks = reader.ReadInt64();
                                long lastWriteTicks = reader.ReadInt64();
                                if (string.IsNullOrWhiteSpace(fullPath) || creationTicks <= 0 || lastWriteTicks <= 0)
                                    throw new InvalidDataException("Invalid disk file metadata in cache stamp.");
                                stamps[j] = InputStamp.ForFile(relativePath, fullPath, length, creationTicks, lastWriteTicks);
                            }
                        }

                        if (!hasDiskFile)
                            throw new InvalidDataException("Cache entry must contain at least one disk file stamp.");

                        m_Entries.Add(setKey, new Entry(digest, lastAccessTicks, stamps));
                    }

                    if (stream.Position != stream.Length)
                        throw new InvalidDataException("Trailing unexpected bytes at end of cache payload.");
                }
            }

            private static bool IsValidSha256Hex(string value)
            {
                if (string.IsNullOrEmpty(value) || value.Length != Sha256HexLength)
                    return false;
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                    if (!isHex)
                        return false;
                }
                return true;
            }

            private static bool BytesEqual(byte[] left, byte[] right)
            {
                if (ReferenceEquals(left, right))
                    return true;
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                for (int i = 0; i < left.Length; i++)
                {
                    if (left[i] != right[i])
                        return false;
                }
                return true;
            }

            private sealed class Entry
            {
                internal readonly string Digest;
                internal readonly InputStamp[] Stamps;
                internal long LastAccessUtcTicks;

                internal Entry(string digest, long lastAccessUtcTicks, InputStamp[] stamps)
                {
                    Digest = digest;
                    LastAccessUtcTicks = lastAccessUtcTicks;
                    Stamps = stamps;
                }
            }

            private readonly struct InputStamp
            {
                internal readonly string RelativePath;
                internal readonly bool IsMemory;
                internal readonly string FullPath;
                internal readonly long Length;
                internal readonly long CreationUtcTicks;
                internal readonly long LastWriteUtcTicks;
                internal readonly byte[] MemorySha256;

                private InputStamp(
                    string relativePath,
                    bool isMemory,
                    string fullPath,
                    long length,
                    long creationUtcTicks,
                    long lastWriteUtcTicks,
                    byte[] memorySha256)
                {
                    RelativePath = relativePath;
                    IsMemory = isMemory;
                    FullPath = fullPath;
                    Length = length;
                    CreationUtcTicks = creationUtcTicks;
                    LastWriteUtcTicks = lastWriteUtcTicks;
                    MemorySha256 = memorySha256;
                }

                internal static InputStamp ForFile(string relativePath, string fullPath, long length, long creationUtcTicks, long lastWriteUtcTicks)
                {
                    return new InputStamp(relativePath, false, fullPath, length, creationUtcTicks, lastWriteUtcTicks, null);
                }

                internal static InputStamp ForMemory(string relativePath, long length, byte[] memorySha256)
                {
                    return new InputStamp(relativePath, true, null, length, 0L, 0L, memorySha256);
                }

                internal bool Matches(InputStamp other)
                {
                    if (IsMemory != other.IsMemory
                        || Length != other.Length
                        || !string.Equals(RelativePath, other.RelativePath, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    if (IsMemory)
                        return BytesEqual(MemorySha256, other.MemorySha256);

                    return CreationUtcTicks == other.CreationUtcTicks
                        && LastWriteUtcTicks == other.LastWriteUtcTicks
                        && string.Equals(FullPath, other.FullPath, StringComparison.Ordinal);
                }
            }
        }
    }
}
