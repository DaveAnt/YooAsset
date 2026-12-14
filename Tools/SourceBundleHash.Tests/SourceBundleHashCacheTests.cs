using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xunit;
using YooAsset.Editor;

namespace YooAsset.SourceHash.Tests
{
    /// <summary>
    /// <see cref="SourceBundleHash.Cache"/> 增量免重读缓存契约与破坏性边界测试：
    /// 锁定「零字节差异、命中零读盘、任意变更必失效、3 秒竞态保护、同时间戳异路径隔离、损坏文件自愈」六条硬不变量。
    /// </summary>
    public sealed class SourceBundleHashCacheTests : IDisposable
    {
        private readonly string m_Root;
        private DateTime m_NowUtc;

        public SourceBundleHashCacheTests()
        {
            m_Root = Path.Combine(Path.GetTempPath(), "SourceBundleHashCacheTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(m_Root);
            m_NowUtc = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        }

        public void Dispose()
        {
            if (Directory.Exists(m_Root))
                Directory.Delete(m_Root, true);
        }

        /// <summary>稳定文件首次计算后落缓存，二次计算命中缓存且底层磁盘文件打开次数为 0，摘要与无缓存完全一致。</summary>
        [Fact]
        public void StableFiles_SecondComputeHitsCacheWithZeroFileOpens()
        {
            DateTime fileTime = m_NowUtc.AddMinutes(-10);
            string assetPath = WriteStampedFile("PlayerBolt.prefab", "prefab-v1", fileTime, fileTime);
            string metaPath = WriteStampedFile("PlayerBolt.prefab.meta", "guid: 1111", fileTime, fileTime);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            string expected = SourceBundleHash.Compute(new[]
            {
                new SourceBundleHash.Source("Assets/PlayerBolt.prefab", assetPath),
                new SourceBundleHash.Source("Assets/PlayerBolt.prefab.meta", metaPath)
            });
            var firstAsset = new SourceBundleHash.Source("Assets/PlayerBolt.prefab", assetPath);
            var firstMeta = new SourceBundleHash.Source("Assets/PlayerBolt.prefab.meta", metaPath);
            string firstCached = SourceBundleHash.Compute(new[] { firstAsset, firstMeta }, cache);

            Assert.Equal(expected, firstCached);
            Assert.Equal(0, cache.Hits);
            Assert.Equal(1, cache.Misses);
            Assert.Equal(1, cache.EntryCount);
            Assert.Equal(1, firstAsset.FileOpenCount);
            Assert.Equal(1, firstMeta.FileOpenCount);

            var secondAsset = new SourceBundleHash.Source("Assets/PlayerBolt.prefab", assetPath);
            var secondMeta = new SourceBundleHash.Source("Assets/PlayerBolt.prefab.meta", metaPath);
            string secondCached = SourceBundleHash.Compute(new[] { secondMeta, secondAsset }, cache);

            Assert.Equal(expected, secondCached);
            Assert.Equal(1, cache.Hits);
            Assert.Equal(1, cache.Misses);
            Assert.Equal(0, secondAsset.FileOpenCount);
            Assert.Equal(0, secondMeta.FileOpenCount);
        }

        /// <summary>混合源（大磁盘容器 + 内存 virtual-meta）：两者未变时零读盘命中；virtual-meta 变 1 字节立即失效重算。</summary>
        [Fact]
        public void MixedDiskContainerAndVirtualMeta_CachesDiskReadAndInvalidatesOnMetaByteChange()
        {
            DateTime fileTime = m_NowUtc.AddHours(-2);
            string builtinFile = WriteStampedFile("unity_builtin_extra", new string('B', 65536), fileTime, fileTime);
            byte[] metaV1 = Encoding.UTF8.GetBytes("GameMain.UnityBuiltinObjects.v1:shader-A");
            byte[] metaV2 = Encoding.UTF8.GetBytes("GameMain.UnityBuiltinObjects.v1:shader-B");
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            string expectedV1 = SourceBundleHash.Compute(new[]
            {
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra", builtinFile),
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra.virtual-meta", bytes: metaV1)
            });

            // 首次：读盘 1 次并入缓存
            var disk1 = new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra", builtinFile);
            Assert.Equal(expectedV1, SourceBundleHash.Compute(new[]
            {
                disk1,
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra.virtual-meta", bytes: (byte[])metaV1.Clone())
            }, cache));
            Assert.Equal(1, disk1.FileOpenCount);

            // 二次：virtual-meta 内容相同（不同 byte[] 实例），磁盘大文件 0 次打开直接命中
            var disk2 = new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra", builtinFile);
            Assert.Equal(expectedV1, SourceBundleHash.Compute(new[]
            {
                disk2,
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra.virtual-meta", bytes: (byte[])metaV1.Clone())
            }, cache));
            Assert.Equal(0, disk2.FileOpenCount);
            Assert.Equal(1, cache.Hits);

            // 三次：virtual-meta 长度相同但改了 1 个字节 -> 必须失效重算
            var disk3 = new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra", builtinFile);
            string actualV2 = SourceBundleHash.Compute(new[]
            {
                disk3,
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra.virtual-meta", bytes: metaV2)
            }, cache);
            string expectedV2 = SourceBundleHash.Compute(new[]
            {
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra", builtinFile),
                new SourceBundleHash.Source("Unity/Resources/unity_builtin_extra.virtual-meta", bytes: metaV2)
            });
            Assert.NotEqual(expectedV1, actualV2);
            Assert.Equal(expectedV2, actualV2);
            Assert.Equal(1, disk3.FileOpenCount);
        }

        /// <summary>同字节长度改内容（改 mtime、或保留旧 mtime 但改变 CreationTime）、改 .meta、增删文件、改相对路径均立即失效。</summary>
        [Fact]
        public void AnySourceOrMetadataMutation_InvalidatesCacheAndUpdatesToExactNewDigest()
        {
            DateTime t0 = m_NowUtc.AddMinutes(-30);
            string assetPath = WriteStampedFile("mat.mat", "COLOR_RED_", t0, t0);
            string metaPath = WriteStampedFile("mat.mat.meta", "META_V1_", t0, t0);
            string extraPath = WriteStampedFile("tex.png", "PNG_BYTES", t0, t0);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            string h1 = ComputeBoth(cache,
                new SourceBundleHash.Source("Assets/mat.mat", assetPath),
                new SourceBundleHash.Source("Assets/mat.mat.meta", metaPath));

            // 1) 同长度（10 字节）改内容 + 更新 LastWriteTimeUtc（精确到 1 个 tick = 100ns 变化也必须失效）
            DateTime t0PlusOneTick = new DateTime(t0.Ticks + 1, DateTimeKind.Utc);
            WriteStampedFile("mat.mat", "COLOR_GRN_", t0, t0PlusOneTick);
            string h2 = ComputeBoth(cache,
                new SourceBundleHash.Source("Assets/mat.mat", assetPath),
                new SourceBundleHash.Source("Assets/mat.mat.meta", metaPath));
            Assert.NotEqual(h1, h2);

            // 2) 模拟外部工具通过临时文件替换并刻意还原旧 LastWriteTimeUtc，但 CreationTimeUtc 变了 1 个 tick
            DateTime creationPlusOneTick = new DateTime(t0.Ticks + 1, DateTimeKind.Utc);
            WriteStampedFile("mat.mat", "COLOR_BLU_", creationPlusOneTick, t0PlusOneTick);
            string h3 = ComputeBoth(cache,
                new SourceBundleHash.Source("Assets/mat.mat", assetPath),
                new SourceBundleHash.Source("Assets/mat.mat.meta", metaPath));
            Assert.NotEqual(h2, h3);

            // 3) 主资源不变，只改 .meta（同长度）
            WriteStampedFile("mat.mat.meta", "META_V2_", t0, t0PlusOneTick);
            string h4 = ComputeBoth(cache,
                new SourceBundleHash.Source("Assets/mat.mat", assetPath),
                new SourceBundleHash.Source("Assets/mat.mat.meta", metaPath));
            Assert.NotEqual(h3, h4);

            // 4) 包内多加一个依赖文件
            string h5 = ComputeBoth(cache,
                new SourceBundleHash.Source("Assets/mat.mat", assetPath),
                new SourceBundleHash.Source("Assets/mat.mat.meta", metaPath),
                new SourceBundleHash.Source("Assets/tex.png", extraPath));
            Assert.NotEqual(h4, h5);

            // 5) 物理文件没变，但规范相对路径大小写变了
            string h6 = ComputeBoth(cache,
                new SourceBundleHash.Source("Assets/Mat.mat", assetPath),
                new SourceBundleHash.Source("Assets/mat.mat.meta", metaPath));
            Assert.NotEqual(h4, h6);
        }

        /// <summary>不同物理路径即使拥有完全相同的相对路径、字节长度、CreationTime 与 LastWriteTime，也绝不串用缓存。</summary>
        [Fact]
        public void DistinctPhysicalFilesWithIdenticalRelativePathSizeAndTimestamps_NeverCollide()
        {
            DateTime stamp = m_NowUtc.AddMinutes(-20);
            string fileA = WriteStampedFile("dirA/item.txt", "AAAAA", stamp, stamp);
            string fileB = WriteStampedFile("dirB/item.txt", "BBBBB", stamp, stamp);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            string hashA = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/item.txt", fileA) }, cache);
            string hashB = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/item.txt", fileB) }, cache);

            Assert.Equal(SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/item.txt", fileA) }), hashA);
            Assert.Equal(SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/item.txt", fileB) }), hashB);
            Assert.NotEqual(hashA, hashB);
        }

        /// <summary>
        /// 3 秒竞态时间窗保护：文件刚写入时首次计算不落缓存；即使在同一时钟 tick 内被原地覆写为等长新内容，
        /// 后续计算也不会返回脏旧哈希；待时钟推进超过 3 秒后才安全固化进缓存。
        /// </summary>
        [Fact]
        public void RacyWindowGuard_PreventsSameTickInPlaceOverwriteFromPoisoningCache()
        {
            DateTime writeTick = m_NowUtc;
            string path = WriteStampedFile("racy.bytes", "OLD_1234", writeTick, writeTick);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            // 在文件修改后仅 500ms 计算：必须返回真实哈希，但拒绝写入缓存
            m_NowUtc = writeTick.AddMilliseconds(500);
            string oldHash = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/racy.bytes", path) }, cache);
            Assert.Equal(0, cache.EntryCount);
            Assert.Equal(1, cache.RacySkips);

            // 极端场景：同一时钟 tick 原地改写成等长不同字节，且 CreationTime/LastWriteTime 完全未变！
            WriteStampedFile("racy.bytes", "NEW_5678", writeTick, writeTick);

            // 时钟推进到 5 秒后再次计算：因为之前未落脏缓存，必须读出 NEW_5678 的新哈希，并在此刻安全入缓存
            m_NowUtc = writeTick.AddSeconds(5);
            string newHash = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/racy.bytes", path) }, cache);
            string expectedNew = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/racy.bytes", path) });

            Assert.NotEqual(oldHash, newHash);
            Assert.Equal(expectedNew, newHash);
            Assert.Equal(1, cache.EntryCount);

            // 再算一次：此时已过竞态窗，0 次读盘命中
            var probe = new SourceBundleHash.Source("Assets/racy.bytes", path);
            Assert.Equal(expectedNew, SourceBundleHash.Compute(new[] { probe }, cache));
            Assert.Equal(0, probe.FileOpenCount);
        }

        /// <summary>已被缓存的旧文件在竞态窗内被修改时，旧缓存条目必须立即驱逐，且未来时间戳文件永不入缓存。</summary>
        [Fact]
        public void RacyModificationEvictsOldCachedEntry_AndFutureTimestampsNeverCache()
        {
            DateTime t0 = m_NowUtc.AddMinutes(-5);
            string path = WriteStampedFile("cfg.txt", "v1", t0, t0);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/cfg.txt", path) }, cache);
            Assert.Equal(1, cache.EntryCount);

            // 刚修改（距当前仅 100ms）：不仅本次重算新值，且必须把旧缓存项当场删掉
            DateTime recent = m_NowUtc.AddMilliseconds(-100);
            WriteStampedFile("cfg.txt", "v2", t0, recent);
            string v2 = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/cfg.txt", path) }, cache);
            Assert.Equal(SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/cfg.txt", path) }), v2);
            Assert.Equal(0, cache.EntryCount);

            // 未来时间戳（时钟回拨/异常 touch）：绝不缓存
            DateTime future = m_NowUtc.AddHours(1);
            WriteStampedFile("cfg.txt", "v3", t0, future);
            string v3 = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/cfg.txt", path) }, cache);
            Assert.Equal(SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/cfg.txt", path) }), v3);
            Assert.Equal(0, cache.EntryCount);
        }

        /// <summary>磁盘持久化往返命中、单比特篡改/截断/坏魔数自动丢弃自愈、DeleteFile 清空生效。</summary>
        [Fact]
        public void DiskPersistence_RoundTripsAndSelfHealsOnCorruptionOrDelete()
        {
            DateTime t0 = m_NowUtc.AddMinutes(-15);
            string assetPath = WriteStampedFile("hero.prefab", "HERO_DATA", t0, t0);
            string cacheFile = Path.Combine(m_Root, "Library", "SourceBundleHashCache.v1.bin");

            var writerCache = new SourceBundleHash.Cache(() => m_NowUtc);
            string expected = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/hero.prefab", assetPath) }, writerCache);
            Assert.True(writerCache.TrySave(cacheFile));
            Assert.True(File.Exists(cacheFile));
            Assert.False(writerCache.IsDirty);

            // 1) 新进程/新实例从磁盘加载后直接命中（0 次打开原文件）
            var warnings = new List<string>();
            SourceBundleHash.Cache loaded = SourceBundleHash.Cache.LoadOrCreate(cacheFile, warnings.Add, () => m_NowUtc);
            Assert.Empty(warnings);
            Assert.Equal(1, loaded.EntryCount);
            var unreadSource = new SourceBundleHash.Source("Assets/hero.prefab", assetPath);
            Assert.Equal(expected, SourceBundleHash.Compute(new[] { unreadSource }, loaded));
            Assert.Equal(0, unreadSource.FileOpenCount);
            Assert.Equal(1, loaded.Hits);

            // 2) 篡改缓存文件末尾 1 个比特 -> SHA-256 校验拦截，发出告警并回退重算真实源文件
            byte[] raw = File.ReadAllBytes(cacheFile);
            raw[raw.Length - 1] ^= 0x01;
            File.WriteAllBytes(cacheFile, raw);

            SourceBundleHash.Cache healed = SourceBundleHash.Cache.LoadOrCreate(cacheFile, warnings.Add, () => m_NowUtc);
            Assert.Single(warnings);
            Assert.Equal(0, healed.EntryCount);
            var rereadSource = new SourceBundleHash.Source("Assets/hero.prefab", assetPath);
            Assert.Equal(expected, SourceBundleHash.Compute(new[] { rereadSource }, healed));
            Assert.Equal(1, rereadSource.FileOpenCount);
            Assert.True(healed.TrySave(cacheFile));

            // 3) ClearBuildCacheFiles 删缓存文件后重新加载为空
            SourceBundleHash.Cache.DeleteFile(cacheFile);
            Assert.False(File.Exists(cacheFile));
            SourceBundleHash.Cache afterClear = SourceBundleHash.Cache.LoadOrCreate(cacheFile, warnings.Add, () => m_NowUtc);
            Assert.Equal(0, afterClear.EntryCount);
        }

        /// <summary>启用缓存时，同路径不同内容的冲突输入以及跨 bundle 同哈希冲突依然严格抛错，不被缓存掩盖。</summary>
        [Fact]
        public void ConflictGuardsStillThrowWhenCacheIsEnabled()
        {
            DateTime t0 = m_NowUtc.AddMinutes(-10);
            string fileA = WriteStampedFile("a1.txt", "same", t0, t0);
            string fileB = WriteStampedFile("a2.txt", "diff", t0, t0);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);

            // 先预热 fileA
            SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/a.txt", fileA) }, cache);

            // 同相对路径传两个冲突文件，即使第一个已预热，也必须在去重阶段拒绝
            Assert.Throws<InvalidOperationException>(() => SourceBundleHash.Compute(new[]
            {
                new SourceBundleHash.Source("Assets/a.txt", fileA),
                new SourceBundleHash.Source("Assets\\a.txt", fileB)
            }, cache));

            // 两个不同 bundle 产出同一目标源哈希文件名，命中缓存时同样拒绝
            var duplicateBundles = new Dictionary<string, IEnumerable<SourceBundleHash.Source>>
            {
                ["bundle_1"] = new[] { new SourceBundleHash.Source("Assets/a.txt", fileA) },
                ["bundle_2"] = new[] { new SourceBundleHash.Source("Assets/a.txt", fileA) }
            };
            Assert.Throws<InvalidOperationException>(() => SourceBundleHash.CreateBundleNames(duplicateBundles, cache));
        }

        /// <summary>读盘计算期间若文件被外部并发改写（前后两次元数据不一致），绝不把可能撕裂的结果写入缓存。</summary>
        [Fact]
        public void ConcurrentMidReadFileModification_IsRejectedFromEnteringCache()
        {
            DateTime t0 = m_NowUtc.AddMinutes(-20);
            DateTime t1 = m_NowUtc.AddMinutes(-10);
            string filePath = WriteStampedFile("streaming.bin", "BEFORE_READ", t0, t0);
            var cache = new SourceBundleHash.Cache(() => m_NowUtc);
            var source = new SourceBundleHash.Source("Assets/streaming.bin", filePath);

            string digest = cache.ComputeOrGet(new[] { source }, _ =>
            {
                // 模拟读盘流式计算中途外部工具修改了文件时间戳/内容
                WriteStampedFile("streaming.bin", "DURING_READ", t0, t1);
                return "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            });

            Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", digest);
            Assert.Equal(0, cache.EntryCount);
            Assert.Equal(1, cache.RacySkips);

            // 下一次正常计算必须重新读盘算出 DURING_READ 的真实哈希
            string realAfter = SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/streaming.bin", filePath) }, cache);
            Assert.Equal(SourceBundleHash.Compute(new[] { new SourceBundleHash.Source("Assets/streaming.bin", filePath) }), realAfter);
            Assert.Equal(1, cache.EntryCount);
        }

        /// <summary>坏魔数、截断半截文件、空文件等损坏形态全部安全丢弃并告警，绝不抛异常阻断构建。</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(12)]
        [InlineData(63)]
        public void TruncatedOrBadHeaderCacheFiles_AreSafelyDiscarded(int length)
        {
            string cacheFile = Path.Combine(m_Root, "corrupt-" + length + ".bin");
            byte[] garbage = new byte[length];
            for (int i = 0; i < length; i++)
                garbage[i] = (byte)(i + 1);
            File.WriteAllBytes(cacheFile, garbage);

            var warnings = new List<string>();
            SourceBundleHash.Cache loaded = SourceBundleHash.Cache.LoadOrCreate(cacheFile, warnings.Add, () => m_NowUtc);

            Assert.Single(warnings);
            Assert.Equal(0, loaded.EntryCount);
            Assert.True(loaded.IsDirty);
        }

        private string ComputeBoth(SourceBundleHash.Cache cache, params SourceBundleHash.Source[] sources)
        {
            string cached = SourceBundleHash.Compute(sources, cache);
            string uncached = SourceBundleHash.Compute(sources);
            Assert.Equal(uncached, cached);
            return cached;
        }

        private string WriteStampedFile(string relativeFileName, string content, DateTime creationUtc, DateTime lastWriteUtc)
        {
            string fullPath = Path.Combine(m_Root, relativeFileName.Replace('/', Path.DirectorySeparatorChar));
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullPath, Encoding.UTF8.GetBytes(content));
            File.SetCreationTimeUtc(fullPath, creationUtc);
            File.SetLastWriteTimeUtc(fullPath, lastWriteUtc);
            return fullPath;
        }
    }
}
