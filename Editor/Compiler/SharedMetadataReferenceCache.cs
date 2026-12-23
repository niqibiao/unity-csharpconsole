using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Zh1Zh1.CSharpConsole.Editor.Compiler
{
    /// <summary>
    /// Process-wide reference-counted cache of Roslyn <see cref="AssemblyMetadata"/> and
    /// <see cref="PortableExecutableReference"/> instances keyed by normalized file path.
    ///
    /// Roslyn's <c>MetadataReference.CreateFromFile</c> allocates an independent native PE
    /// buffer (<c>NativeHeapMemoryBlock</c> via <c>Marshal.AllocHGlobal</c>) on every call.
    /// Sharing one <see cref="AssemblyMetadata"/> across all REPL compiler sessions reduces
    /// native <c>Untracked</c> PE memory from <c>O(sessions * assemblies)</c> to a single
    /// bounded set while preventing use-after-free via explicit borrow leases.
    /// </summary>
    internal static class SharedMetadataReferenceCache
    {
        public const int DEFAULT_MAX_CACHED_ASSEMBLIES = 1024;

        private static readonly object s_Lock = new object();
        private static readonly Dictionary<string, Entry> s_EntriesByPath =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private static readonly long s_DefaultStatThrottleTicks = Stopwatch.Frequency; // 1.0 second
        private static readonly MethodInfo s_CreateMetadataFromStreamWithOptions = FindCreateFromStreamWithOptionsMethod(out s_PrefetchMetadataOption);
        private static readonly object s_PrefetchMetadataOption;

        private static int s_MaxCachedAssemblies = DEFAULT_MAX_CACHED_ASSEMBLIES;
        private static long s_StatThrottleTicks = s_DefaultStatThrottleTicks;
        private static long s_CacheEpoch = 1;
        private static int s_ActiveMetadataCount;
        private static int s_TotalDisposedMetadataCount;

        public static int MaxCachedAssemblies
        {
            get
            {
                lock (s_Lock)
                {
                    return s_MaxCachedAssemblies;
                }
            }
            set
            {
                if (value < 1)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "MaxCachedAssemblies must be at least 1.");
                }

                List<AssemblyMetadata> toDispose = null;
                lock (s_Lock)
                {
                    s_MaxCachedAssemblies = value;
                    TrimExcessLocked(excludePath: null, ref toDispose);
                }

                DisposeAllOutsideLock(toDispose);
            }
        }

        internal static long CurrentStatThrottleTicks => Volatile.Read(ref s_StatThrottleTicks);

        internal static double StatThrottleSeconds
        {
            get => Volatile.Read(ref s_StatThrottleTicks) / (double)Stopwatch.Frequency;
            set
            {
                var ticks = value <= 0.0 ? 0L : (long)(value * Stopwatch.Frequency);
                Volatile.Write(ref s_StatThrottleTicks, ticks);
            }
        }

        /// <summary>
        /// Monotonically increasing epoch incremented whenever an existing cached DLL changes
        /// on disk or the cache is cleared. Stateful compilers compare this against their
        /// captured epoch to refresh cached reference arrays after hot-reload overwrites.
        /// </summary>
        public static long CurrentEpoch => Interlocked.Read(ref s_CacheEpoch);

        internal static int CachedEntryCount
        {
            get
            {
                lock (s_Lock)
                {
                    return s_EntriesByPath.Count;
                }
            }
        }

        internal static int ActiveMetadataCount => Volatile.Read(ref s_ActiveMetadataCount);

        internal static int TotalDisposedMetadataCount => Volatile.Read(ref s_TotalDisposedMetadataCount);

        internal readonly struct FileStamp : IEquatable<FileStamp>
        {
            public readonly long Length;
            public readonly long LastWriteUtcTicks;

            public FileStamp(long length, long lastWriteUtcTicks)
            {
                Length = length;
                LastWriteUtcTicks = lastWriteUtcTicks;
            }

            public bool Equals(FileStamp other)
            {
                return Length == other.Length && LastWriteUtcTicks == other.LastWriteUtcTicks;
            }

            public override bool Equals(object obj)
            {
                return obj is FileStamp other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (Length.GetHashCode() * 397) ^ LastWriteUtcTicks.GetHashCode();
                }
            }
        }

        internal sealed class Entry
        {
            public readonly string FullPath;
            public readonly FileStamp Stamp;
            public readonly AssemblyMetadata Metadata;
            public readonly PortableExecutableReference Reference;

            // Guarded by s_Lock. Table residency holds 1 baseline reference until retired.
            public int RefCount;
            public bool Retired;
            public long LastUsedTicks;
            public long LastStatVerifiedTicks;

            public Entry(
                string fullPath,
                FileStamp stamp,
                AssemblyMetadata metadata,
                PortableExecutableReference reference,
                long nowTicks)
            {
                FullPath = fullPath;
                Stamp = stamp;
                Metadata = metadata;
                Reference = reference;
                RefCount = 2; // 1 for cache residency + 1 for the initial caller Lease
                LastUsedTicks = nowTicks;
                LastStatVerifiedTicks = nowTicks;
            }
        }

        /// <summary>
        /// Idempotent reference-counted lease keeping the underlying <see cref="AssemblyMetadata"/>
        /// native PE block alive while owned by a compiler or compilation seed.
        /// </summary>
        internal sealed class Lease : IDisposable
        {
            private Entry m_Entry;
            private int m_Disposed;

            internal Lease(Entry entry)
            {
                m_Entry = entry ?? throw new ArgumentNullException(nameof(entry));
            }

            public string FullPath => m_Entry?.FullPath ?? "";

            public FileStamp Stamp => m_Entry != null ? m_Entry.Stamp : default;

            public PortableExecutableReference Reference
            {
                get
                {
                    var entry = Volatile.Read(ref m_Entry);
                    if (entry == null || Volatile.Read(ref m_Disposed) != 0)
                    {
                        throw new ObjectDisposedException(nameof(Lease));
                    }

                    return entry.Reference;
                }
            }

            internal int CurrentRefCountForTesting
            {
                get
                {
                    var entry = m_Entry;
                    if (entry == null)
                    {
                        return 0;
                    }

                    lock (s_Lock)
                    {
                        return entry.RefCount;
                    }
                }
            }

            internal bool IsRetiredForTesting
            {
                get
                {
                    var entry = m_Entry;
                    if (entry == null)
                    {
                        return true;
                    }

                    lock (s_Lock)
                    {
                        return entry.Retired;
                    }
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_Disposed, 1) != 0)
                {
                    return;
                }

                var entry = Interlocked.Exchange(ref m_Entry, null);
                if (entry != null)
                {
                    ReleaseEntry(entry);
                }
            }

            internal Lease Retain()
            {
                var entry = Volatile.Read(ref m_Entry);
                if (entry == null || Volatile.Read(ref m_Disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(Lease));
                }

                return RetainEntry(entry);
            }
        }

        public static string NormalizePath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new ArgumentException("Assembly path cannot be null or empty.", nameof(rawPath));
            }

            return Path.GetFullPath(rawPath);
        }

        public static bool TryReadFileStamp(string fullPath, out FileStamp stamp)
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                stamp = default;
                return false;
            }

            stamp = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
            return true;
        }

        public static Lease Acquire(string rawPath, bool bypassStatThrottle = false)
        {
            var fullPath = NormalizePath(rawPath);
            var throttleTicks = Volatile.Read(ref s_StatThrottleTicks);

            if (!bypassStatThrottle && throttleTicks > 0)
            {
                var fastNow = Stopwatch.GetTimestamp();
                lock (s_Lock)
                {
                    if (s_EntriesByPath.TryGetValue(fullPath, out var hotEntry)
                        && !hotEntry.Retired
                        && (fastNow - hotEntry.LastStatVerifiedTicks) < throttleTicks)
                    {
                        hotEntry.RefCount++;
                        hotEntry.LastUsedTicks = fastNow;
                        return new Lease(hotEntry);
                    }
                }
            }

            if (!TryReadFileStamp(fullPath, out var currentStamp))
            {
                throw new FileNotFoundException($"Assembly file does not exist: '{fullPath}'", fullPath);
            }

            List<AssemblyMetadata> toDispose = null;
            lock (s_Lock)
            {
                if (s_EntriesByPath.TryGetValue(fullPath, out var existing))
                {
                    var verifyTicks = Stopwatch.GetTimestamp();
                    if (!existing.Retired && existing.Stamp.Equals(currentStamp))
                    {
                        existing.RefCount++;
                        existing.LastUsedTicks = verifyTicks;
                        existing.LastStatVerifiedTicks = verifyTicks;
                        return new Lease(existing);
                    }

                    // File length or write timestamp changed on disk: retire the stale entry immediately.
                    s_EntriesByPath.Remove(fullPath);
                    RetireEntryLocked(existing, ref toDispose);
                    Interlocked.Increment(ref s_CacheEpoch);
                }
            }

            DisposeAllOutsideLock(toDispose);
            toDispose = null;

            // Load PE metadata eagerly outside s_Lock and close the file handle immediately so
            // hot-rebuilt DLLs on Windows never hit sharing violations while cached.
            var metadata = LoadAssemblyMetadataWithoutFileLock(fullPath);
            Interlocked.Increment(ref s_ActiveMetadataCount);
            PortableExecutableReference reference;
            try
            {
                reference = metadata.GetReference(filePath: fullPath);
            }
            catch
            {
                DisposeSingleMetadata(metadata);
                throw;
            }

            AssemblyMetadata duplicateLoser = null;
            Lease resultLease;
            lock (s_Lock)
            {
                var nowTicks = Stopwatch.GetTimestamp();
                if (s_EntriesByPath.TryGetValue(fullPath, out var concurrentWinner))
                {
                    if (!concurrentWinner.Retired && concurrentWinner.Stamp.Equals(currentStamp))
                    {
                        concurrentWinner.RefCount++;
                        concurrentWinner.LastUsedTicks = nowTicks;
                        concurrentWinner.LastStatVerifiedTicks = nowTicks;
                        duplicateLoser = metadata;
                        resultLease = new Lease(concurrentWinner);
                    }
                    else
                    {
                        s_EntriesByPath.Remove(fullPath);
                        RetireEntryLocked(concurrentWinner, ref toDispose);
                        Interlocked.Increment(ref s_CacheEpoch);

                        var replacement = new Entry(fullPath, currentStamp, metadata, reference, nowTicks);
                        s_EntriesByPath[fullPath] = replacement;
                        TrimExcessLocked(excludePath: fullPath, ref toDispose);
                        resultLease = new Lease(replacement);
                    }
                }
                else
                {
                    var created = new Entry(fullPath, currentStamp, metadata, reference, nowTicks);
                    s_EntriesByPath[fullPath] = created;
                    TrimExcessLocked(excludePath: fullPath, ref toDispose);
                    resultLease = new Lease(created);
                }
            }

            if (duplicateLoser != null)
            {
                DisposeSingleMetadata(duplicateLoser);
            }

            DisposeAllOutsideLock(toDispose);
            return resultLease;
        }

        public static void NotifyExternalChange()
        {
            Interlocked.Increment(ref s_CacheEpoch);
        }

        /// <summary>
        /// Retires all cached entries and drops the table's baseline references. Entries with
        /// no active compiler leases are disposed immediately; in-flight entries are disposed
        /// deterministically as soon as their last <see cref="Lease"/> is disposed.
        /// </summary>
        public static void ClearAndRetireAll()
        {
            List<AssemblyMetadata> toDispose = null;
            lock (s_Lock)
            {
                if (s_EntriesByPath.Count > 0)
                {
                    foreach (var kvp in s_EntriesByPath)
                    {
                        RetireEntryLocked(kvp.Value, ref toDispose);
                    }

                    s_EntriesByPath.Clear();
                }

                Interlocked.Increment(ref s_CacheEpoch);
            }

            DisposeAllOutsideLock(toDispose);
        }

        private static MethodInfo FindCreateFromStreamWithOptionsMethod(out object prefetchMetadataOption)
        {
            prefetchMetadataOption = null;
            try
            {
                foreach (var method in typeof(AssemblyMetadata).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (!string.Equals(method.Name, nameof(AssemblyMetadata.CreateFromStream), StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var parameters = method.GetParameters();
                    if (parameters.Length == 2
                        && parameters[0].ParameterType == typeof(Stream)
                        && parameters[1].ParameterType.IsEnum
                        && string.Equals(parameters[1].ParameterType.Name, "PEStreamOptions", StringComparison.Ordinal))
                    {
                        prefetchMetadataOption = Enum.Parse(parameters[1].ParameterType, "PrefetchMetadata");
                        return method;
                    }
                }
            }
            catch
            {
                prefetchMetadataOption = null;
            }

            return null;
        }

        private static AssemblyMetadata LoadAssemblyMetadataWithoutFileLock(string fullPath)
        {
            if (s_CreateMetadataFromStreamWithOptions != null && s_PrefetchMetadataOption != null)
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                try
                {
                    return (AssemblyMetadata)s_CreateMetadataFromStreamWithOptions.Invoke(null, new object[] { fs, s_PrefetchMetadataOption });
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                }
            }

            byte[] peBytes;
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length > int.MaxValue)
                {
                    throw new IOException($"Assembly file exceeds maximum buffered length: '{fullPath}'");
                }

                peBytes = new byte[fs.Length];
                var offset = 0;
                while (offset < peBytes.Length)
                {
                    var read = fs.Read(peBytes, offset, peBytes.Length - offset);
                    if (read <= 0)
                    {
                        break;
                    }

                    offset += read;
                }

                if (offset != peBytes.Length)
                {
                    Array.Resize(ref peBytes, offset);
                }
            }

            var ms = new MemoryStream(peBytes, 0, peBytes.Length, writable: false, publiclyVisible: true);
            return AssemblyMetadata.CreateFromStream(ms, leaveOpen: false);
        }

        private static Lease RetainEntry(Entry entry)
        {
            lock (s_Lock)
            {
                if (entry.RefCount <= 0)
                {
                    throw new ObjectDisposedException(nameof(Lease));
                }

                entry.RefCount++;
                entry.LastUsedTicks = Stopwatch.GetTimestamp();
                return new Lease(entry);
            }
        }

        private static void ReleaseEntry(Entry entry)
        {
            AssemblyMetadata toDispose = null;
            lock (s_Lock)
            {
                entry.RefCount--;
                if (entry.Retired && entry.RefCount <= 0)
                {
                    toDispose = entry.Metadata;
                }
            }

            if (toDispose != null)
            {
                DisposeSingleMetadata(toDispose);
            }
        }

        private static void RetireEntryLocked(Entry entry, ref List<AssemblyMetadata> toDispose)
        {
            if (entry == null || entry.Retired)
            {
                return;
            }

            entry.Retired = true;
            entry.RefCount--; // Drop cache table residency reference
            if (entry.RefCount <= 0)
            {
                if (toDispose == null)
                {
                    toDispose = new List<AssemblyMetadata>();
                }

                toDispose.Add(entry.Metadata);
            }
        }

        private static void TrimExcessLocked(string excludePath, ref List<AssemblyMetadata> toDispose)
        {
            while (s_EntriesByPath.Count > s_MaxCachedAssemblies)
            {
                string oldestKey = null;
                Entry oldestEntry = null;
                var oldestTicks = long.MaxValue;

                // Pass 1: prefer evicting entries with RefCount == 1 (no external compiler/seed Lease).
                foreach (var kvp in s_EntriesByPath)
                {
                    if (excludePath != null && string.Equals(kvp.Key, excludePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (kvp.Value.RefCount == 1 && kvp.Value.LastUsedTicks < oldestTicks)
                    {
                        oldestTicks = kvp.Value.LastUsedTicks;
                        oldestKey = kvp.Key;
                        oldestEntry = kvp.Value;
                    }
                }

                // Pass 2: fallback to global oldest only when every entry is currently held externally.
                if (oldestKey == null)
                {
                    oldestTicks = long.MaxValue;
                    foreach (var kvp in s_EntriesByPath)
                    {
                        if (excludePath != null && string.Equals(kvp.Key, excludePath, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (kvp.Value.LastUsedTicks < oldestTicks)
                        {
                            oldestTicks = kvp.Value.LastUsedTicks;
                            oldestKey = kvp.Key;
                            oldestEntry = kvp.Value;
                        }
                    }
                }

                if (oldestKey == null)
                {
                    break;
                }

                s_EntriesByPath.Remove(oldestKey);
                RetireEntryLocked(oldestEntry, ref toDispose);
            }
        }

        private static void DisposeAllOutsideLock(List<AssemblyMetadata> toDispose)
        {
            if (toDispose == null)
            {
                return;
            }

            for (var i = 0; i < toDispose.Count; i++)
            {
                DisposeSingleMetadata(toDispose[i]);
            }
        }

        private static void DisposeSingleMetadata(AssemblyMetadata metadata)
        {
            if (metadata == null)
            {
                return;
            }

            try
            {
                metadata.Dispose();
            }
            catch (Exception e)
            {
                ConsoleLog.Warning($"Failed to dispose AssemblyMetadata: {e.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref s_ActiveMetadataCount);
                Interlocked.Increment(ref s_TotalDisposedMetadataCount);
            }
        }
    }
}
