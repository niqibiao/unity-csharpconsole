using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Zh1Zh1.CSharpConsole.Editor.Compiler
{
    /// <summary>
    /// Reference-counted cache of pre-bound seed <see cref="CSharpCompilation"/> instances
    /// for stateless (<c>ephemeral = true</c>) compilations.
    ///
    /// While <see cref="SharedMetadataReferenceCache"/> deduplicates native PE memory blocks,
    /// Roslyn's managed <c>ReferenceManager</c> (<c>PEAssemblySymbol</c> graph, ~10 MiB for ~209 DLLs)
    /// is only reused when deriving from an existing <see cref="CSharpCompilation"/> with the same
    /// <c>AssemblyName</c>, references, and <see cref="MetadataImportOptions"/>. Forking from a warm
    /// seed drops per-call Boehm GC managed allocations from ~10.24 MiB to under 250 KiB.
    /// </summary>
    internal static class StatelessSeedCache
    {
        public const string SeedAssemblyName = "CSharpConsole_StatelessSeed";
        public const int DEFAULT_MAX_CACHED_SEEDS = 4;

        private static readonly object s_Lock = new object();
        private static readonly SyntaxTree s_EmptyScriptTree =
            CSharpSyntaxTree.ParseText("", new CSharpParseOptions(kind: SourceCodeKind.Script));

        private static readonly Dictionary<SeedKey, SeedSlot> s_Seeds = new Dictionary<SeedKey, SeedSlot>();
        private static int s_MaxCachedSeeds = DEFAULT_MAX_CACHED_SEEDS;
        internal static Func<string, string[]> EnumerateDirectoryDllsForTesting;

        internal readonly struct SeedKey : IEquatable<SeedKey>
        {
            public readonly bool UseOnlyRuntimeReferences;
            public readonly string NormalizedRuntimeDllPath;
            public readonly bool IncludeCompilerPluginReferences;

            public SeedKey(bool useOnlyRuntimeReferences, string normalizedRuntimeDllPath, bool includeCompilerPluginReferences)
            {
                UseOnlyRuntimeReferences = useOnlyRuntimeReferences;
                NormalizedRuntimeDllPath = normalizedRuntimeDllPath ?? "";
                IncludeCompilerPluginReferences = includeCompilerPluginReferences;
            }

            public bool Equals(SeedKey other)
            {
                return UseOnlyRuntimeReferences == other.UseOnlyRuntimeReferences
                    && IncludeCompilerPluginReferences == other.IncludeCompilerPluginReferences
                    && string.Equals(NormalizedRuntimeDllPath, other.NormalizedRuntimeDllPath, StringComparison.OrdinalIgnoreCase);
            }

            public override bool Equals(object obj)
            {
                return obj is SeedKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = UseOnlyRuntimeReferences ? 1 : 0;
                    hash = (hash * 397) ^ (IncludeCompilerPluginReferences ? 1 : 0);
                    hash = (hash * 397) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(NormalizedRuntimeDllPath);
                    return hash;
                }
            }
        }

        internal sealed class SeedSlot
        {
            public readonly SeedKey Key;
            public readonly long CapturedEpoch;
            public readonly string[] CustomDirectoryDllPaths;
            public readonly SharedMetadataReferenceCache.FileStamp[] CustomDirectoryStamps;
            public readonly SharedMetadataReferenceCache.Lease[] ReferenceLeases;
            public readonly CSharpCompilation SeedIgnoreAccessibility;
            public readonly CSharpCompilation SeedStrictAccessibility;

            public int ActiveBorrows;
            public bool Retired;
            public long LastUsedTicks;
            public long LastVerifiedTicks;
            private int m_LeasesReleased;

            public SeedSlot(
                SeedKey key,
                long capturedEpoch,
                string[] customDirectoryDllPaths,
                SharedMetadataReferenceCache.FileStamp[] customDirectoryStamps,
                SharedMetadataReferenceCache.Lease[] referenceLeases,
                CSharpCompilation seedIgnoreAccessibility,
                CSharpCompilation seedStrictAccessibility)
            {
                Key = key;
                CapturedEpoch = capturedEpoch;
                CustomDirectoryDllPaths = customDirectoryDllPaths;
                CustomDirectoryStamps = customDirectoryStamps;
                ReferenceLeases = referenceLeases;
                SeedIgnoreAccessibility = seedIgnoreAccessibility;
                SeedStrictAccessibility = seedStrictAccessibility;
                ActiveBorrows = 1; // 1 for cache residency
                var nowTicks = Stopwatch.GetTimestamp();
                LastUsedTicks = nowTicks;
                LastVerifiedTicks = nowTicks;
            }

            public CSharpCompilation ForkStatelessCompilation(SyntaxTree userTree, string uniqueScriptClassName, bool ignoreAccessibility)
            {
                var seed = ignoreAccessibility ? SeedIgnoreAccessibility : SeedStrictAccessibility;
                var nextOptions = seed.Options.WithScriptClassName(uniqueScriptClassName);
                if (ignoreAccessibility)
                {
                    BaseREPLCompiler.EnsureIgnoreAccessibilityOption(nextOptions);
                }

                return seed
                    .ReplaceSyntaxTree(s_EmptyScriptTree, userTree)
                    .WithOptions(nextOptions);
            }

            public void ReleaseUnderlyingLeases()
            {
                if (Interlocked.Exchange(ref m_LeasesReleased, 1) != 0)
                {
                    return;
                }

                if (ReferenceLeases == null)
                {
                    return;
                }

                for (var i = 0; i < ReferenceLeases.Length; i++)
                {
                    ReferenceLeases[i]?.Dispose();
                }
            }
        }

        internal sealed class SeedBorrowScope : IDisposable
        {
            private SeedSlot m_Slot;
            private int m_Disposed;

            public SeedBorrowScope(SeedSlot slot)
            {
                m_Slot = slot ?? throw new ArgumentNullException(nameof(slot));
            }

            public SeedSlot Slot
            {
                get
                {
                    var slot = Volatile.Read(ref m_Slot);
                    if (slot == null || Volatile.Read(ref m_Disposed) != 0)
                    {
                        throw new ObjectDisposedException(nameof(SeedBorrowScope));
                    }

                    return slot;
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_Disposed, 1) != 0)
                {
                    return;
                }

                var slot = Interlocked.Exchange(ref m_Slot, null);
                if (slot != null)
                {
                    ReleaseBorrow(slot);
                }
            }
        }

        internal static int CachedSeedCount
        {
            get
            {
                lock (s_Lock)
                {
                    return s_Seeds.Count;
                }
            }
        }

        public static SeedBorrowScope BorrowOrBuild(
            SeedKey key,
            Func<(SharedMetadataReferenceCache.Lease[] leases, string[] customDllPaths, SharedMetadataReferenceCache.FileStamp[] customStamps)> referenceLoader,
            Func<string, bool, CSharpCompilationOptions> optionsFactory)
        {
            SeedSlot candidate = null;
            lock (s_Lock)
            {
                if (s_Seeds.TryGetValue(key, out var existing) && !existing.Retired)
                {
                    existing.ActiveBorrows++;
                    existing.LastUsedTicks = Stopwatch.GetTimestamp();
                    candidate = existing;
                }
            }

            if (candidate != null)
            {
                var handedOff = false;
                try
                {
                    if (IsSlotStillValid(candidate))
                    {
                        var scope = new SeedBorrowScope(candidate);
                        handedOff = true;
                        return scope;
                    }

                    // Underlying DLLs changed on disk or cache epoch advanced: retire stale seed and rebuild.
                    RetireSpecificSlot(key, candidate);
                }
                catch
                {
                    RetireSpecificSlot(key, candidate);
                    throw;
                }
                finally
                {
                    if (!handedOff)
                    {
                        ReleaseBorrow(candidate);
                    }
                }
            }

            var (leases, customPaths, customStamps) = referenceLoader();
            var epochAfterLoad = SharedMetadataReferenceCache.CurrentEpoch;
            SeedSlot builtSlot;
            try
            {
                var metadataRefs = new MetadataReference[leases.Length];
                for (var i = 0; i < leases.Length; i++)
                {
                    metadataRefs[i] = leases[i].Reference;
                }

                var ignoreOptions = optionsFactory(SeedAssemblyName, true);
                var strictOptions = optionsFactory(SeedAssemblyName, false);

                var seedIgnore = CSharpCompilation.CreateScriptCompilation(
                    SeedAssemblyName,
                    s_EmptyScriptTree,
                    metadataRefs,
                    ignoreOptions,
                    previousScriptCompilation: null,
                    returnType: typeof(object));

                var seedStrict = CSharpCompilation.CreateScriptCompilation(
                    SeedAssemblyName,
                    s_EmptyScriptTree,
                    metadataRefs,
                    strictOptions,
                    previousScriptCompilation: null,
                    returnType: typeof(object));

                // Pre-bind ReferenceManager once so subsequent forks reuse the PEAssemblySymbol graph.
                seedIgnore.GetDiagnostics();
                seedStrict.GetDiagnostics();

                builtSlot = new SeedSlot(
                    key,
                    epochAfterLoad,
                    customPaths,
                    customStamps,
                    leases,
                    seedIgnore,
                    seedStrict);
            }
            catch
            {
                if (leases != null)
                {
                    for (var i = 0; i < leases.Length; i++)
                    {
                        leases[i]?.Dispose();
                    }
                }

                throw;
            }

            List<SeedSlot> toRelease = null;
            SeedSlot duplicateLoser = null;
            SeedSlot chosen;
            lock (s_Lock)
            {
                if (s_Seeds.TryGetValue(key, out var concurrent) && !concurrent.Retired
                    && concurrent.CapturedEpoch == builtSlot.CapturedEpoch)
                {
                    concurrent.ActiveBorrows++;
                    concurrent.LastUsedTicks = Stopwatch.GetTimestamp();
                    duplicateLoser = builtSlot;
                    chosen = concurrent;
                }
                else
                {
                    if (concurrent != null)
                    {
                        s_Seeds.Remove(key);
                        RetireSlotLocked(concurrent, ref toRelease);
                    }

                    builtSlot.ActiveBorrows = 2; // 1 for cache table + 1 for caller scope
                    builtSlot.LastUsedTicks = Stopwatch.GetTimestamp();
                    s_Seeds[key] = builtSlot;
                    TrimExcessLocked(excludeKey: key, ref toRelease);
                    chosen = builtSlot;
                }
            }

            duplicateLoser?.ReleaseUnderlyingLeases();
            ReleaseSlotsOutsideLock(toRelease);
            return new SeedBorrowScope(chosen);
        }

        public static void ClearAll()
        {
            List<SeedSlot> toRelease = null;
            lock (s_Lock)
            {
                foreach (var kvp in s_Seeds)
                {
                    RetireSlotLocked(kvp.Value, ref toRelease);
                }

                s_Seeds.Clear();
            }

            ReleaseSlotsOutsideLock(toRelease);
        }

        private static bool IsSlotStillValid(SeedSlot slot)
        {
            if (slot.CapturedEpoch != SharedMetadataReferenceCache.CurrentEpoch)
            {
                return false;
            }

            var dir = slot.Key.NormalizedRuntimeDllPath;
            if (string.IsNullOrEmpty(dir))
            {
                return true;
            }

            var throttleTicks = SharedMetadataReferenceCache.CurrentStatThrottleTicks;
            var nowTicks = Stopwatch.GetTimestamp();
            if (throttleTicks > 0 && (nowTicks - Volatile.Read(ref slot.LastVerifiedTicks)) < throttleTicks)
            {
                return true;
            }

            if (!Directory.Exists(dir))
            {
                if (!slot.Key.UseOnlyRuntimeReferences && (slot.CustomDirectoryDllPaths == null || slot.CustomDirectoryDllPaths.Length == 0))
                {
                    Volatile.Write(ref slot.LastVerifiedTicks, Stopwatch.GetTimestamp());
                    return true;
                }

                return false;
            }

            var enumerateDlls = EnumerateDirectoryDllsForTesting;
            var currentFiles = enumerateDlls != null
                ? enumerateDlls(dir)
                : Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories);
            var recordedPaths = slot.CustomDirectoryDllPaths ?? Array.Empty<string>();
            if (currentFiles.Length != recordedPaths.Length)
            {
                SharedMetadataReferenceCache.NotifyExternalChange();
                return false;
            }

            for (var i = 0; i < recordedPaths.Length; i++)
            {
                if (!SharedMetadataReferenceCache.TryReadFileStamp(recordedPaths[i], out var liveStamp)
                    || !liveStamp.Equals(slot.CustomDirectoryStamps[i]))
                {
                    SharedMetadataReferenceCache.NotifyExternalChange();
                    return false;
                }
            }

            Volatile.Write(ref slot.LastVerifiedTicks, Stopwatch.GetTimestamp());
            return true;
        }

        private static void RetireSpecificSlot(SeedKey key, SeedSlot target)
        {
            List<SeedSlot> toRelease = null;
            lock (s_Lock)
            {
                if (s_Seeds.TryGetValue(key, out var current) && ReferenceEquals(current, target))
                {
                    s_Seeds.Remove(key);
                    RetireSlotLocked(current, ref toRelease);
                }
            }

            ReleaseSlotsOutsideLock(toRelease);
        }

        private static void ReleaseBorrow(SeedSlot slot)
        {
            var shouldReleaseLeases = false;
            lock (s_Lock)
            {
                slot.ActiveBorrows--;
                if (slot.Retired && slot.ActiveBorrows <= 0)
                {
                    shouldReleaseLeases = true;
                }
            }

            if (shouldReleaseLeases)
            {
                slot.ReleaseUnderlyingLeases();
            }
        }

        private static void RetireSlotLocked(SeedSlot slot, ref List<SeedSlot> toRelease)
        {
            if (slot == null || slot.Retired)
            {
                return;
            }

            slot.Retired = true;
            slot.ActiveBorrows--; // Drop table residency borrow
            if (slot.ActiveBorrows <= 0)
            {
                if (toRelease == null)
                {
                    toRelease = new List<SeedSlot>();
                }

                toRelease.Add(slot);
            }
        }

        private static void TrimExcessLocked(SeedKey excludeKey, ref List<SeedSlot> toRelease)
        {
            while (s_Seeds.Count > s_MaxCachedSeeds)
            {
                SeedKey? oldestKey = null;
                SeedSlot oldestSlot = null;
                var oldestTicks = long.MaxValue;

                foreach (var kvp in s_Seeds)
                {
                    if (kvp.Key.Equals(excludeKey))
                    {
                        continue;
                    }

                    if (kvp.Value.LastUsedTicks < oldestTicks)
                    {
                        oldestTicks = kvp.Value.LastUsedTicks;
                        oldestKey = kvp.Key;
                        oldestSlot = kvp.Value;
                    }
                }

                if (!oldestKey.HasValue)
                {
                    break;
                }

                s_Seeds.Remove(oldestKey.Value);
                RetireSlotLocked(oldestSlot, ref toRelease);
            }
        }

        private static void ReleaseSlotsOutsideLock(List<SeedSlot> slots)
        {
            if (slots == null)
            {
                return;
            }

            for (var i = 0; i < slots.Count; i++)
            {
                slots[i]?.ReleaseUnderlyingLeases();
            }
        }
    }
}
