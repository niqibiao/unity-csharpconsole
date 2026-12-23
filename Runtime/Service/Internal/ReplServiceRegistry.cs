using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Zh1Zh1.CSharpConsole.Interface;

namespace Zh1Zh1.CSharpConsole.Service.Internal
{
    internal sealed class CompilerSlot
    {
        public readonly IREPLCompiler Compiler;
        public readonly string SessionGeneration = Guid.NewGuid().ToString("N");
        public int ActiveBorrows;
        public bool Retired;

        public CompilerSlot(IREPLCompiler compiler)
        {
            Compiler = compiler ?? throw new ArgumentNullException(nameof(compiler));
        }
    }

    internal sealed class ExecutorSlot
    {
        public readonly IREPLExecutor Executor;
        public readonly string SessionGeneration;
        public int HighestExecutedSubmissionId = -1;

        public ExecutorSlot(IREPLExecutor executor, string sessionGeneration)
        {
            Executor = executor ?? throw new ArgumentNullException(nameof(executor));
            SessionGeneration = sessionGeneration ?? "";
        }
    }

    internal sealed class CompilerBorrowScope : IDisposable
    {
        private ReplServiceRegistry _registry;
        private CompilerSlot _slot;
        private int _disposed;

        public CompilerBorrowScope(ReplServiceRegistry registry, CompilerSlot slot)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _slot = slot ?? throw new ArgumentNullException(nameof(slot));
        }

        public IREPLCompiler Compiler => _slot?.Compiler;

        public string SessionGeneration => _slot?.SessionGeneration ?? "";

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var registry = Interlocked.Exchange(ref _registry, null);
            var slot = Interlocked.Exchange(ref _slot, null);
            registry?.ReleaseCompilerBorrow(slot);
        }
    }

    internal sealed class ReplServiceRegistry
    {
        public const double DEFAULT_IDLE_TIMEOUT_SECONDS = 21600.0; // 6 hours
        public const int DEFAULT_MAX_SESSIONS = 1024;
        internal const string SESSION_EXPIRED_PREFIX = "[REPL SESSION EXPIRED]";
        internal const string SESSION_EXPIRED_ERROR_CODE = "session_expired";

        private readonly object _syncRoot = new object();
        private readonly Dictionary<(string uuid, string path), ExecutorSlot> _executors =
            new Dictionary<(string uuid, string path), ExecutorSlot>();
        private readonly Dictionary<(string uuid, string path), CompilerSlot> _compilers =
            new Dictionary<(string uuid, string path), CompilerSlot>();
        private readonly Dictionary<string, double> _lastAccessTimes =
            new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _runtimeCompileSets =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _runtimeBuildGuids =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private readonly int? _overrideMaxSessions;
        private readonly double? _overrideIdleTimeoutSeconds;
        private double _lastEvictionCheckTimestamp = -1.0;

        public ReplServiceRegistry()
        {
        }

        internal ReplServiceRegistry(int maxSessions, double idleTimeoutSeconds)
        {
            if (maxSessions < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSessions), "maxSessions must be at least 1.");
            }

            _overrideMaxSessions = maxSessions;
            _overrideIdleTimeoutSeconds = idleTimeoutSeconds;
        }

        private int EffectiveMaxSessions =>
            Math.Max(1, _overrideMaxSessions ?? ConsoleServiceConfig.MaxRetainedSessions);

        private double EffectiveIdleTimeoutSeconds =>
            _overrideIdleTimeoutSeconds ?? ConsoleServiceConfig.SessionIdleTimeoutSeconds;

        internal int SessionCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _lastAccessTimes.Count;
                }
            }
        }

        internal int CompilerSlotCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _compilers.Count;
                }
            }
        }

        internal int ExecutorCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _executors.Count;
                }
            }
        }

        internal int RuntimeCompileSetCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _runtimeCompileSets.Count;
                }
            }
        }

        internal int RuntimeBuildGuidCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _runtimeBuildGuids.Count;
                }
            }
        }

        /// <summary>
        /// Keyed under a null path, which no runtime compile set has: a completion made
        /// before a runtime session's first submission lands here, and must not become the
        /// compiler that submission gets when it compiles against no set.
        /// </summary>
        public CompilerBorrowScope BorrowEditorREPLCompiler(string uuid, Func<IREPLCompiler> generator)
        {
            if (generator == null)
            {
                throw new ArgumentNullException(nameof(generator));
            }

            EvictIdleSessionsIfDue();

            var sessionId = uuid ?? "";
            var key = (sessionId, (string)null);
            return BorrowOrCreateCompiler(key, sessionId, () => generator.Invoke());
        }

        internal static string BuildSessionExpiredMessage(string sessionId, int submissionId, string detail)
        {
            var label = string.IsNullOrEmpty(sessionId) ? "<anonymous>" : sessionId;
            return $"{SESSION_EXPIRED_PREFIX}\n"
                + $"Runtime session '{label}' cannot continue at Submission#{submissionId}: {detail}.\n"
                + "No submission was executed. Reset this session or use a new --session id, then rebuild from its first submission.";
        }

        public IREPLExecutor FetchExecutor(string uuid, Func<IREPLExecutor> generator)
        {
            if (generator == null)
            {
                throw new ArgumentNullException(nameof(generator));
            }

            EvictIdleSessionsIfDue();

            var sessionId = uuid ?? "";
            var key = (sessionId, "");
            List<IDisposable> toDispose = null;
            ExecutorSlot slot;

            lock (_syncRoot)
            {
                if (!_executors.TryGetValue(key, out slot))
                {
                    EnsureSessionCapacityLocked(sessionId, ref toDispose);
                    slot = new ExecutorSlot(generator.Invoke(), "");
                    _executors[key] = slot;
                }

                TouchSessionLocked(sessionId);
            }

            DisposeAllOutsideLock(toDispose);
            return slot.Executor;
        }

        internal bool TryAcquireRuntimeExecutorForSubmission(
            string uuid,
            string sessionGeneration,
            int submissionId,
            Func<IREPLExecutor> generator,
            out ExecutorSlot slot,
            out string errorMessage)
        {
            if (generator == null)
            {
                throw new ArgumentNullException(nameof(generator));
            }

            EvictIdleSessionsIfDue();

            var sessionId = uuid ?? "";
            var generation = sessionGeneration ?? "";
            var isDirect = string.IsNullOrEmpty(generation);
            var key = (sessionId, "");
            List<IDisposable> toDispose = null;
            slot = null;
            errorMessage = null;

            lock (_syncRoot)
            {
                _executors.TryGetValue(key, out var existing);

                if (submissionId < 0 && isDirect)
                {
                    // Direct clients can send unnumbered classes without a compiler generation.
                    if (existing == null)
                    {
                        EnsureSessionCapacityLocked(sessionId, ref toDispose);
                        existing = new ExecutorSlot(generator.Invoke(), "");
                        _executors[key] = existing;
                    }

                    TouchSessionLocked(sessionId);
                    slot = existing;
                }
                else if (submissionId == 0)
                {
                    if (existing != null)
                    {
                        _executors.Remove(key);
                        AddDisposable(ref toDispose, existing.Executor as IDisposable);
                    }

                    EnsureSessionCapacityLocked(sessionId, ref toDispose);
                    existing = new ExecutorSlot(generator.Invoke(), generation);
                    _executors[key] = existing;
                    TouchSessionLocked(sessionId);
                    slot = existing;
                }
                else if (submissionId > 0)
                {
                    if (existing == null)
                    {
                        PruneAccessTimeIfEmptyLocked(sessionId);
                        errorMessage = BuildSessionExpiredMessage(
                            sessionId,
                            submissionId,
                            "no prior runtime execution state exists on the Player");
                    }
                    else if (!isDirect
                        && !string.Equals(existing.SessionGeneration, generation, StringComparison.Ordinal))
                    {
                        // A late request from an older generation must not tear down the active rebuilt executor.
                        errorMessage = BuildSessionExpiredMessage(
                            sessionId,
                            submissionId,
                            "the Player executor belongs to a different session generation");
                    }
                    else if (existing.HighestExecutedSubmissionId < submissionId - 1)
                    {
                        if (string.Equals(existing.SessionGeneration, generation, StringComparison.Ordinal))
                        {
                            _executors.Remove(key);
                            AddDisposable(ref toDispose, existing.Executor as IDisposable);
                            PruneAccessTimeIfEmptyLocked(sessionId);
                        }

                        errorMessage = BuildSessionExpiredMessage(
                            sessionId,
                            submissionId,
                            $"the Player only has state through Submission#{existing.HighestExecutedSubmissionId}");
                    }
                    else if (existing.Executor is Executor.REPLExecutor replExec
                        && !replExec.HasPriorStateFor(submissionId))
                    {
                        if (string.Equals(existing.SessionGeneration, generation, StringComparison.Ordinal))
                        {
                            _executors.Remove(key);
                            AddDisposable(ref toDispose, existing.Executor as IDisposable);
                            PruneAccessTimeIfEmptyLocked(sessionId);
                        }

                        errorMessage = BuildSessionExpiredMessage(
                            sessionId,
                            submissionId,
                            "prior submission closures are missing from the Player executor");
                    }
                    else
                    {
                        TouchSessionLocked(sessionId);
                        slot = existing;
                    }
                }
                else
                {
                    // Non-empty generation without a submission index.
                    if (existing != null
                        && !string.Equals(existing.SessionGeneration, generation, StringComparison.Ordinal))
                    {
                        // Do not remove or dispose the active executor from another generation.
                        errorMessage = BuildSessionExpiredMessage(
                            sessionId,
                            submissionId,
                            "the Player executor belongs to a different session generation");
                    }
                    else
                    {
                        if (existing == null)
                        {
                            EnsureSessionCapacityLocked(sessionId, ref toDispose);
                            existing = new ExecutorSlot(generator.Invoke(), generation);
                            _executors[key] = existing;
                        }

                        TouchSessionLocked(sessionId);
                        slot = existing;
                    }
                }
            }

            DisposeAllOutsideLock(toDispose);
            return slot != null;
        }

        internal void RecordRuntimeSubmissionExecuted(ExecutorSlot slot, int submissionId)
        {
            if (slot == null || submissionId < 0)
            {
                return;
            }

            if (slot.Executor is Executor.REPLExecutor replExec
                && !replExec.HasStateForSubmission(submissionId))
            {
                return;
            }

            lock (_syncRoot)
            {
                if (submissionId > slot.HighestExecutedSubmissionId)
                {
                    slot.HighestExecutedSubmissionId = submissionId;
                }
            }
        }

        internal bool InvalidateRuntimeCompilerGeneration(string sessionId, string sessionGeneration)
        {
            if (string.IsNullOrEmpty(sessionGeneration))
            {
                return false;
            }

            var normalizedId = sessionId ?? "";
            List<IDisposable> toDispose = null;
            var removedAny = false;

            lock (_syncRoot)
            {
                List<(string uuid, string path)> keysToRemove = null;
                foreach (var kvp in _compilers)
                {
                    if (kvp.Key.path != null
                        && string.Equals(kvp.Key.uuid, normalizedId, StringComparison.Ordinal)
                        && string.Equals(kvp.Value.SessionGeneration, sessionGeneration, StringComparison.Ordinal))
                    {
                        if (keysToRemove == null)
                        {
                            keysToRemove = new List<(string uuid, string path)>();
                        }

                        keysToRemove.Add(kvp.Key);
                    }
                }

                if (keysToRemove != null)
                {
                    for (var i = 0; i < keysToRemove.Count; i++)
                    {
                        if (RemoveAndRetireCompilerLocked(keysToRemove[i], ref toDispose))
                        {
                            removedAny = true;
                        }
                    }
                }

                if (removedAny)
                {
                    var hasRemainingRuntimeCompiler = false;
                    foreach (var key in _compilers.Keys)
                    {
                        if (key.path != null && string.Equals(key.uuid, normalizedId, StringComparison.Ordinal))
                        {
                            hasRemainingRuntimeCompiler = true;
                            break;
                        }
                    }

                    if (!hasRemainingRuntimeCompiler)
                    {
                        _runtimeCompileSets.Remove(normalizedId);
                        _runtimeBuildGuids.Remove(normalizedId);
                    }

                    PruneAccessTimeIfEmptyLocked(normalizedId);
                }
            }

            DisposeAllOutsideLock(toDispose);
            return removedAny;
        }

        public CompilerBorrowScope BorrowRuntimeREPLCompiler(string uuid, string runtimeDllPath, Func<string, IREPLCompiler> generator)
        {
            if (generator == null)
            {
                throw new ArgumentNullException(nameof(generator));
            }

            EvictIdleSessionsIfDue();

            var sessionId = uuid ?? "";
            var path = runtimeDllPath ?? "";
            var key = (sessionId, path);
            return BorrowOrCreateCompiler(key, sessionId, () => generator.Invoke(runtimeDllPath));
        }

        /// <summary>
        /// Records the compile set a runtime session's submissions are compiled against,
        /// which the editor resolves itself when the client names none -- so a completion
        /// for the session, which names none either, can use the same one. A session's
        /// submissions only chain within one set, so when the set changes, the compilers
        /// the session had under any other set -- or the editor compiler a completion made
        /// before its first submission -- are dropped rather than left holding their
        /// references.
        /// </summary>
        public void UseRuntimeCompileSet(string uuid, string compileSetPath, string registeredBuildGuid = null)
        {
            var sessionId = uuid ?? "";
            var path = compileSetPath ?? "";
            List<IDisposable> toDispose = null;

            lock (_syncRoot)
            {
                EnsureSessionCapacityLocked(sessionId, ref toDispose);

                var buildChanged = registeredBuildGuid != null
                    && _runtimeBuildGuids.TryGetValue(sessionId, out var previousBuildGuid)
                    && !CompileSetStore.SameBuild(previousBuildGuid, registeredBuildGuid);

                if (registeredBuildGuid != null)
                {
                    _runtimeBuildGuids[sessionId] = registeredBuildGuid;
                }
                else
                {
                    _runtimeBuildGuids.Remove(sessionId);
                }

                TouchSessionLocked(sessionId);
                if (buildChanged || !_runtimeCompileSets.TryGetValue(sessionId, out var current) || current != path)
                {
                    _runtimeCompileSets[sessionId] = path;
                    List<(string uuid, string path)> staleKeys = null;
                    foreach (var kvp in _compilers)
                    {
                        if (string.Equals(kvp.Key.uuid, sessionId, StringComparison.Ordinal)
                            && (buildChanged || !string.Equals(kvp.Key.path, path, StringComparison.Ordinal)))
                        {
                            if (staleKeys == null)
                            {
                                staleKeys = new List<(string uuid, string path)>();
                            }

                            staleKeys.Add(kvp.Key);
                        }
                    }

                    if (staleKeys != null)
                    {
                        for (var i = 0; i < staleKeys.Count; i++)
                        {
                            RemoveAndRetireCompilerLocked(staleKeys[i], ref toDispose);
                        }
                    }
                }
            }

            DisposeAllOutsideLock(toDispose);
        }

        /// <summary>
        /// Resolve a bound build's current decision for completion, including registrations
        /// made by another client. Explicit DLL paths keep their last-submission behavior.
        /// A forgotten decision must not fall back to Editor references.
        /// </summary>
        public string FindRuntimeCompileSet(string uuid)
        {
            var sessionId = uuid ?? "";
            string boundBuildGuid;
            lock (_syncRoot)
            {
                _runtimeBuildGuids.TryGetValue(sessionId, out boundBuildGuid);
            }

            if (boundBuildGuid != null)
            {
                if (!CompileSetStore.TryLookup(boundBuildGuid, out var setDirectory))
                {
                    throw new InvalidOperationException($"[REPL ALIGNMENT REQUIRED] No compile set decision remains for build {boundBuildGuid}. Register its compile set or skip alignment before requesting completion.");
                }

                UseRuntimeCompileSet(sessionId, setDirectory, boundBuildGuid);
            }

            lock (_syncRoot)
            {
                return _runtimeCompileSets.TryGetValue(sessionId, out var path) ? path : null;
            }
        }

        public bool RemoveEditorCompiler(string sessionId)
        {
            var normalizedId = sessionId ?? "";
            List<IDisposable> toDispose = null;
            bool removed;

            lock (_syncRoot)
            {
                removed = RemoveAndRetireCompilerLocked((normalizedId, null), ref toDispose);
                if (removed)
                {
                    PruneAccessTimeIfEmptyLocked(normalizedId);
                }
            }

            DisposeAllOutsideLock(toDispose);
            return removed;
        }

        public bool RemoveExecutor(string sessionId)
        {
            var normalizedId = sessionId ?? "";
            List<IDisposable> toDispose = null;
            bool removed;

            lock (_syncRoot)
            {
                if (_executors.TryGetValue((normalizedId, ""), out var slot))
                {
                    _executors.Remove((normalizedId, ""));
                    removed = true;
                    AddDisposable(ref toDispose, slot.Executor as IDisposable);

                    PruneAccessTimeIfEmptyLocked(normalizedId);
                }
                else
                {
                    removed = false;
                }
            }

            DisposeAllOutsideLock(toDispose);
            return removed;
        }

        public bool HasCompilerForSession(string sessionId)
        {
            var normalizedId = sessionId ?? "";
            lock (_syncRoot)
            {
                foreach (var key in _compilers.Keys)
                {
                    if (string.Equals(key.uuid, normalizedId, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public bool HasExecutorForSession(string sessionId)
        {
            var normalizedId = sessionId ?? "";
            lock (_syncRoot)
            {
                return _executors.ContainsKey((normalizedId, ""));
            }
        }

        public bool ResetSessionState(string sessionId)
        {
            var normalizedId = sessionId ?? "";
            List<IDisposable> toDispose = null;
            bool removedAny;

            lock (_syncRoot)
            {
                removedAny = ResetSessionStateLocked(normalizedId, ref toDispose);
            }

            DisposeAllOutsideLock(toDispose);
            return removedAny;
        }

        /// <summary>
        /// Lists addressable named REPL sessions with live compiler or executor state.
        /// Anonymous requests (<c>sessionId == ""</c>) are tracked in <c>_lastAccessTimes</c>
        /// (included in <see cref="SessionCount"/>) so LRU/TTL eviction reclaims them,
        /// but are excluded here because <c>session/inspect</c> and <c>session/reset</c>
        /// require a non-empty <c>sessionId</c>.
        /// </summary>
        public List<SessionStateInfo> ListSessions()
        {
            var states = new Dictionary<string, SessionStateInfo>(StringComparer.Ordinal);

            lock (_syncRoot)
            {
                foreach (var key in _executors.Keys)
                {
                    var sessionId = key.uuid;
                    if (string.IsNullOrEmpty(sessionId))
                    {
                        continue;
                    }

                    var state = GetOrCreateState(states, sessionId);
                    state.hasExecutor = true;
                }

                foreach (var key in _compilers.Keys)
                {
                    var sessionId = key.uuid;
                    if (string.IsNullOrEmpty(sessionId))
                    {
                        continue;
                    }

                    var state = GetOrCreateState(states, sessionId);
                    state.hasCompiler = true;
                }
            }

            return states.Values.OrderBy(state => state.sessionId, StringComparer.Ordinal).ToList();
        }

        public void RemoveCompilersForSession(string sessionId)
        {
            var normalizedId = sessionId ?? "";
            List<IDisposable> toDispose = null;

            lock (_syncRoot)
            {
                _runtimeCompileSets.Remove(normalizedId);
                _runtimeBuildGuids.Remove(normalizedId);

                List<(string uuid, string path)> keysToRemove = null;
                foreach (var key in _compilers.Keys)
                {
                    if (string.Equals(key.uuid, normalizedId, StringComparison.Ordinal))
                    {
                        if (keysToRemove == null)
                        {
                            keysToRemove = new List<(string uuid, string path)>();
                        }

                        keysToRemove.Add(key);
                    }
                }

                if (keysToRemove != null)
                {
                    for (var i = 0; i < keysToRemove.Count; i++)
                    {
                        RemoveAndRetireCompilerLocked(keysToRemove[i], ref toDispose);
                    }
                }

                PruneAccessTimeIfEmptyLocked(normalizedId);
            }

            DisposeAllOutsideLock(toDispose);
        }

        public void ClearAll()
        {
            List<IDisposable> toDispose = null;

            lock (_syncRoot)
            {
                foreach (var slot in _executors.Values)
                {
                    AddDisposable(ref toDispose, slot.Executor as IDisposable);
                }

                foreach (var slot in _compilers.Values)
                {
                    RetireSlotOnlyLocked(slot, ref toDispose);
                }

                _executors.Clear();
                _compilers.Clear();
                _lastAccessTimes.Clear();
                _runtimeCompileSets.Clear();
                _runtimeBuildGuids.Clear();
            }

            DisposeAllOutsideLock(toDispose);
        }

        public int EvictIdleSessions(double idleTimeoutSeconds = double.NaN)
        {
            var threshold = double.IsNaN(idleTimeoutSeconds)
                ? EffectiveIdleTimeoutSeconds
                : idleTimeoutSeconds;

            var now = ServiceTimestamp.Now();
            var evictedCount = 0;
            List<IDisposable> toDispose = null;

            lock (_syncRoot)
            {
                _lastEvictionCheckTimestamp = now;
                if (_lastAccessTimes.Count == 0)
                {
                    return 0;
                }

                List<string> expiredSessions = null;
                foreach (var kvp in _lastAccessTimes)
                {
                    if ((now - kvp.Value) < threshold)
                    {
                        continue;
                    }

                    if (expiredSessions == null)
                    {
                        expiredSessions = new List<string>();
                    }

                    expiredSessions.Add(kvp.Key);
                }

                if (expiredSessions != null)
                {
                    for (var i = 0; i < expiredSessions.Count; i++)
                    {
                        if (ResetSessionStateLocked(expiredSessions[i], ref toDispose))
                        {
                            evictedCount++;
                        }
                    }
                }
            }

            DisposeAllOutsideLock(toDispose);
            return evictedCount;
        }

        public int EvictIdleSessionsIfDue(double minIntervalSeconds = 60.0)
        {
            var now = ServiceTimestamp.Now();
            lock (_syncRoot)
            {
                if (_lastEvictionCheckTimestamp >= 0.0
                    && (now - _lastEvictionCheckTimestamp) < minIntervalSeconds)
                {
                    return 0;
                }

                _lastEvictionCheckTimestamp = now;
                if (_lastAccessTimes.Count == 0)
                {
                    return 0;
                }
            }

            return EvictIdleSessions();
        }

        internal void ReleaseCompilerBorrow(CompilerSlot slot)
        {
            if (slot == null)
            {
                return;
            }

            List<IDisposable> toDispose = null;
            lock (_syncRoot)
            {
                slot.ActiveBorrows--;
                if (slot.Retired && slot.ActiveBorrows <= 0)
                {
                    AddDisposable(ref toDispose, slot.Compiler as IDisposable);
                }

                if (slot.ActiveBorrows == 0 && _lastAccessTimes.Count > EffectiveMaxSessions)
                {
                    TrimSessionsToLimitLocked(EffectiveMaxSessions, excludeSessionId: null, ref toDispose);
                }
            }

            DisposeAllOutsideLock(toDispose);
        }

        private CompilerBorrowScope BorrowOrCreateCompiler(
            (string uuid, string path) key,
            string sessionId,
            Func<IREPLCompiler> factory)
        {
            List<IDisposable> toDispose = null;

            lock (_syncRoot)
            {
                if (_compilers.TryGetValue(key, out var existing) && !existing.Retired)
                {
                    existing.ActiveBorrows++;
                    TouchSessionLocked(sessionId);
                    return new CompilerBorrowScope(this, existing);
                }
            }

            // Instantiate outside _syncRoot so compiler startup never blocks unrelated sessions.
            var createdCompiler = factory();
            IDisposable duplicateLoser = null;
            CompilerSlot chosenSlot;

            lock (_syncRoot)
            {
                if (_compilers.TryGetValue(key, out var concurrent) && !concurrent.Retired)
                {
                    concurrent.ActiveBorrows++;
                    TouchSessionLocked(sessionId);
                    duplicateLoser = createdCompiler as IDisposable;
                    chosenSlot = concurrent;
                }
                else
                {
                    if (concurrent != null)
                    {
                        _compilers.Remove(key);
                        RetireSlotOnlyLocked(concurrent, ref toDispose);
                    }

                    EnsureSessionCapacityLocked(sessionId, ref toDispose);
                    var createdSlot = new CompilerSlot(createdCompiler)
                    {
                        ActiveBorrows = 1
                    };
                    _compilers[key] = createdSlot;
                    TouchSessionLocked(sessionId);
                    chosenSlot = createdSlot;
                }
            }

            SafeDispose(duplicateLoser);
            DisposeAllOutsideLock(toDispose);
            return new CompilerBorrowScope(this, chosenSlot);
        }

        private void EnsureSessionCapacityLocked(string incomingSessionId, ref List<IDisposable> toDispose)
        {
            if (_lastAccessTimes.ContainsKey(incomingSessionId))
            {
                return;
            }

            var targetBeforeInsert = Math.Max(0, EffectiveMaxSessions - 1);
            TrimSessionsToLimitLocked(targetBeforeInsert, incomingSessionId, ref toDispose);
        }

        private void TrimSessionsToLimitLocked(int maxAllowedCount, string excludeSessionId, ref List<IDisposable> toDispose)
        {
            while (_lastAccessTimes.Count > maxAllowedCount)
            {
                string victimSession = null;
                var oldestAccess = double.MaxValue;

                foreach (var kvp in _lastAccessTimes)
                {
                    if (excludeSessionId != null && string.Equals(kvp.Key, excludeSessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (HasActiveBorrowsForSessionLocked(kvp.Key))
                    {
                        continue;
                    }

                    if (kvp.Value < oldestAccess)
                    {
                        oldestAccess = kvp.Value;
                        victimSession = kvp.Key;
                    }
                }

                if (victimSession == null)
                {
                    // All remaining sessions currently have active in-flight compiles; allow transient burst.
                    break;
                }

                ResetSessionStateLocked(victimSession, ref toDispose);
            }
        }

        private void PruneAccessTimeIfEmptyLocked(string normalizedSessionId)
        {
            if (_executors.ContainsKey((normalizedSessionId, ""))
                || _runtimeCompileSets.ContainsKey(normalizedSessionId)
                || _runtimeBuildGuids.ContainsKey(normalizedSessionId))
            {
                return;
            }

            foreach (var key in _compilers.Keys)
            {
                if (string.Equals(key.uuid, normalizedSessionId, StringComparison.Ordinal))
                {
                    return;
                }
            }

            _lastAccessTimes.Remove(normalizedSessionId);
        }

        private bool HasActiveBorrowsForSessionLocked(string sessionId)
        {
            foreach (var kvp in _compilers)
            {
                if (string.Equals(kvp.Key.uuid, sessionId, StringComparison.Ordinal)
                    && kvp.Value.ActiveBorrows > 0)
                {
                    return true;
                }
            }

            return false;
        }

        private bool ResetSessionStateLocked(string normalizedSessionId, ref List<IDisposable> toDispose)
        {
            var removedAny = false;

            if (_executors.TryGetValue((normalizedSessionId, ""), out var slot))
            {
                _executors.Remove((normalizedSessionId, ""));
                removedAny = true;
                AddDisposable(ref toDispose, slot.Executor as IDisposable);
            }

            List<(string uuid, string path)> compilerKeys = null;
            foreach (var key in _compilers.Keys)
            {
                if (string.Equals(key.uuid, normalizedSessionId, StringComparison.Ordinal))
                {
                    if (compilerKeys == null)
                    {
                        compilerKeys = new List<(string uuid, string path)>();
                    }

                    compilerKeys.Add(key);
                }
            }

            if (compilerKeys != null)
            {
                for (var i = 0; i < compilerKeys.Count; i++)
                {
                    if (RemoveAndRetireCompilerLocked(compilerKeys[i], ref toDispose))
                    {
                        removedAny = true;
                    }
                }
            }

            if (_lastAccessTimes.Remove(normalizedSessionId))
            {
                removedAny = true;
            }

            if (_runtimeCompileSets.Remove(normalizedSessionId))
            {
                removedAny = true;
            }

            if (_runtimeBuildGuids.Remove(normalizedSessionId))
            {
                removedAny = true;
            }

            return removedAny;
        }

        private bool RemoveAndRetireCompilerLocked((string uuid, string path) key, ref List<IDisposable> toDispose)
        {
            if (!_compilers.TryGetValue(key, out var slot))
            {
                return false;
            }

            _compilers.Remove(key);
            RetireSlotOnlyLocked(slot, ref toDispose);
            return true;
        }

        private static void RetireSlotOnlyLocked(CompilerSlot slot, ref List<IDisposable> toDispose)
        {
            if (slot == null || slot.Retired)
            {
                return;
            }

            slot.Retired = true;
            if (slot.ActiveBorrows <= 0)
            {
                AddDisposable(ref toDispose, slot.Compiler as IDisposable);
            }
        }

        private static void AddDisposable(ref List<IDisposable> toDispose, IDisposable disposable)
        {
            if (disposable == null)
            {
                return;
            }

            if (toDispose == null)
            {
                toDispose = new List<IDisposable>();
            }

            toDispose.Add(disposable);
        }

        private void TouchSessionLocked(string normalizedSessionId)
        {
            _lastAccessTimes[normalizedSessionId ?? ""] = ServiceTimestamp.Now();
        }

        private static SessionStateInfo GetOrCreateState(Dictionary<string, SessionStateInfo> states, string sessionId)
        {
            if (!states.TryGetValue(sessionId, out var state))
            {
                state = new SessionStateInfo { sessionId = sessionId };
                states[sessionId] = state;
            }

            return state;
        }

        private static void DisposeAllOutsideLock(List<IDisposable> toDispose)
        {
            if (toDispose == null)
            {
                return;
            }

            for (var i = 0; i < toDispose.Count; i++)
            {
                SafeDispose(toDispose[i]);
            }
        }

        private static void SafeDispose(IDisposable disposable)
        {
            if (disposable == null)
            {
                return;
            }

            try
            {
                disposable.Dispose();
            }
            catch (Exception e)
            {
                ConsoleLog.Warning($"Failed to dispose REPL session resource: {e.Message}");
            }
        }
    }
}
