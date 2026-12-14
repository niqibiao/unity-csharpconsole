// Run as an Editor REPL submission. Validates all 7 memory-leak, concurrency, hot-overwrite, and stateless-execution invariants.
var editorAsm = typeof(Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler).Assembly;
var runtimeAsm = typeof(Zh1Zh1.CSharpConsole.Service.ConsoleHttpService).Assembly;
var anyStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
var anyInstance = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

var cacheType = editorAsm.GetType("Zh1Zh1.CSharpConsole.Editor.Compiler.SharedMetadataReferenceCache")
    ?? throw new System.Exception("SharedMetadataReferenceCache type not found");
var seedCacheType = editorAsm.GetType("Zh1Zh1.CSharpConsole.Editor.Compiler.StatelessSeedCache")
    ?? throw new System.Exception("StatelessSeedCache type not found");
var registryType = runtimeAsm.GetType("Zh1Zh1.CSharpConsole.Service.Internal.ReplServiceRegistry")
    ?? throw new System.Exception("ReplServiceRegistry type not found");

System.Func<int> getActiveMetadataCount = () => (int)cacheType.GetProperty("ActiveMetadataCount", anyStatic).GetValue(null);
System.Func<int> getCachedEntryCount = () => (int)cacheType.GetProperty("CachedEntryCount", anyStatic).GetValue(null);
System.Func<int> getDisposedMetadataCount = () => (int)cacheType.GetProperty("TotalDisposedMetadataCount", anyStatic).GetValue(null);
System.Func<long> getCacheEpoch = () => (long)cacheType.GetProperty("CurrentEpoch", anyStatic).GetValue(null);
System.Func<int> getCachedSeedCount = () => (int)seedCacheType.GetProperty("CachedSeedCount", anyStatic).GetValue(null);
System.Action clearMetaCache = () => cacheType.GetMethod("ClearAndRetireAll", anyStatic).Invoke(null, null);
System.Action clearSeedCache = () => seedCacheType.GetMethod("ClearAll", anyStatic).Invoke(null, null);

var scratchRoot = System.IO.Path.GetFullPath("Temp/CSharpConsole/AgentScratch/mem-leak-reg-" + System.Guid.NewGuid().ToString("N"));
System.IO.Directory.CreateDirectory(scratchRoot);
var passSummary = "";

try
{
    // Verify EditorInitializer wired ConsoleHttpService.s_OnClearSessionCaches across the .asmdef boundary.
    var onClearField = typeof(Zh1Zh1.CSharpConsole.Service.ConsoleHttpService).GetField("s_OnClearSessionCaches", anyStatic);
    if (onClearField == null || onClearField.GetValue(null) == null)
    {
        throw new System.Exception("ConsoleHttpService.s_OnClearSessionCaches was not registered by EditorInitializer");
    }

    // Retire pre-existing table entries; any live stateful session running this script keeps its own active leases pinned.
    clearSeedCache();
    clearMetaCache();
    var baselinePinnedMetadataCount = getActiveMetadataCount();
    if (getCachedEntryCount() != 0 || getCachedSeedCount() != 0)
    {
        throw new System.Exception("Cache residency did not clear to 0 before regression run");
    }

    // 1. Cross-session metadata sharing across 50 independent stateful compilers
    var compilers = new System.Collections.Generic.List<Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler>(50);
    var firstCompiler = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();
    compilers.Add(firstCompiler);
    var firstCompile = firstCompiler.Compile("int sharedProbe = 40 + 2; sharedProbe");
    if (firstCompile.assemblyBytes == null)
    {
        throw new System.Exception("Initial compile failed: " + firstCompile.errorMsg);
    }

    var singleSetCount = getCachedEntryCount();
    var expectedActiveDuring50 = baselinePinnedMetadataCount + singleSetCount;
    if (singleSetCount <= 10)
    {
        throw new System.Exception("Unexpectedly small reference set: " + singleSetCount);
    }

    for (var i = 1; i < 50; i++)
    {
        var c = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();
        compilers.Add(c);
        var r = c.Compile($"int s_{i} = {i}; s_{i} + 1");
        if (r.assemblyBytes == null)
        {
            throw new System.Exception($"Session {i} compile failed: {r.errorMsg}");
        }
    }

    if (getCachedEntryCount() != singleSetCount || getActiveMetadataCount() != expectedActiveDuring50)
    {
        throw new System.Exception(
            $"AssemblyMetadata leaked across 50 sessions: cached={getCachedEntryCount()} (expected {singleSetCount}), " +
            $"active={getActiveMetadataCount()} (expected {expectedActiveDuring50})");
    }

    for (var i = 0; i < compilers.Count; i++)
    {
        compilers[i].Dispose();
    }
    compilers.Clear();

    // 2. Bounded LRU (<= 32) + empty session tracking + idle eviction cleanup across all 5 dictionaries
    var isolatedRegistry = System.Activator.CreateInstance(registryType, anyInstance, null, new object[] { 32, 1800.0 }, null);
    var borrowEditorMethod = registryType.GetMethod("BorrowEditorREPLCompiler", anyInstance);
    var useRuntimeSetMethod = registryType.GetMethod("UseRuntimeCompileSet", anyInstance);
    var resetSessionMethod = registryType.GetMethod("ResetSessionState", anyInstance);
    var evictIdleMethod = registryType.GetMethod("EvictIdleSessions", anyInstance);
    var clearAllMethod = registryType.GetMethod("ClearAll", anyInstance);
    System.Func<int> getRegSessions = () => (int)registryType.GetProperty("SessionCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<int> getRegCompilers = () => (int)registryType.GetProperty("CompilerSlotCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<int> getRegRuntimeSets = () => (int)registryType.GetProperty("RuntimeCompileSetCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<int> getRegBuildGuids = () => (int)registryType.GetProperty("RuntimeBuildGuidCount", anyInstance).GetValue(isolatedRegistry);

    System.Func<Zh1Zh1.CSharpConsole.Interface.IREPLCompiler> editorFactory =
        () => new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();

    // Empty session ID ("") must be tracked for eviction, and ResetSessionState(null) must not throw ArgumentNullException.
    using ((System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { "", editorFactory })) { }
    if (getRegSessions() != 1)
    {
        throw new System.Exception("Empty sessionId was not tracked in _lastAccessTimes");
    }
    resetSessionMethod.Invoke(isolatedRegistry, new object[] { null });
    if (getRegSessions() != 0 || getRegCompilers() != 0)
    {
        throw new System.Exception("ResetSessionState(null) did not clear empty session");
    }

    for (var i = 0; i < 50; i++)
    {
        var sid = "lru-" + i;
        useRuntimeSetMethod.Invoke(isolatedRegistry, new object[] { sid, "", System.Guid.NewGuid().ToString("N") });
        using var scope = (System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { sid, editorFactory });
        var comp = (Zh1Zh1.CSharpConsole.Interface.IREPLCompiler)scope.GetType().GetProperty("Compiler", anyInstance).GetValue(scope);
        var res = comp.Compile("1 + 1", null, null);
        if (res.assemblyBytes == null)
        {
            throw new System.Exception("LRU compile failed: " + res.errorMsg);
        }
    }

    if (getRegCompilers() > 32 || getRegSessions() > 32 || getRegRuntimeSets() > 32 || getRegBuildGuids() > 32)
    {
        throw new System.Exception(
            $"LRU bound exceeded: sessions={getRegSessions()}, compilers={getRegCompilers()}, sets={getRegRuntimeSets()}, builds={getRegBuildGuids()}");
    }

    var evicted = (int)evictIdleMethod.Invoke(isolatedRegistry, new object[] { -1.0 });
    if (evicted != 32 || getRegCompilers() != 0 || getRegSessions() != 0 || getRegRuntimeSets() != 0 || getRegBuildGuids() != 0)
    {
        throw new System.Exception(
            $"EvictIdleSessions(-1) left residue: evicted={evicted}, sessions={getRegSessions()}, compilers={getRegCompilers()}, sets={getRegRuntimeSets()}, builds={getRegBuildGuids()}");
    }

    // 3 & 7. Stateless ephemeral compilation + new object[2] execution safety + ReferenceManager < 1.0 MiB allocation gate
    var warmupEditor = Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler.CompileStateless("21 * 2");
    if (warmupEditor.assemblyBytes == null)
    {
        throw new System.Exception("Warmup Editor stateless compile failed: " + warmupEditor.errorMsg);
    }

    var warmupVal = Zh1Zh1.CSharpConsole.Executor.REPLExecutor
        .ExecuteEphemeralAsync(warmupEditor.assemblyBytes, warmupEditor.scriptClass)
        .GetAwaiter().GetResult();
    if (warmupVal?.ToString() != "42")
    {
        throw new System.Exception("ExecuteEphemeralAsync (new object[2]) returned unexpected value: " + warmupVal);
    }

    var warmupRuntime = Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless("", "19 + 23");
    if (warmupRuntime.assemblyBytes == null)
    {
        throw new System.Exception("Warmup Runtime stateless compile failed: " + warmupRuntime.errorMsg);
    }

    var allocBefore = System.GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 100; i++)
    {
        var ep = (i % 2 == 0)
            ? Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler.CompileStateless($"1000 + {i}")
            : Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless("", $"2000 + {i}");
        if (ep.assemblyBytes == null)
        {
            throw new System.Exception($"Ephemeral #{i} failed: {ep.errorMsg}");
        }
    }
    var allocAfter = System.GC.GetAllocatedBytesForCurrentThread();
    var avgBytesPerEphemeral = (allocAfter - allocBefore) / 100.0;
    if (getRegSessions() != 0 || getRegCompilers() != 0)
    {
        throw new System.Exception("Stateless ephemeral compilation polluted ReplServiceRegistry");
    }
    if (avgBytesPerEphemeral >= 1024.0 * 1024.0)
    {
        throw new System.Exception(
            $"Stateless ReferenceManager reuse regression: {avgBytesPerEphemeral / 1024.0:F1} KiB/call (>= 1024 KiB)");
    }

    // 4. Hot-overwritten DLL retires stale SharedMetadataEntry and deterministically disposes old AssemblyMetadata
    var hotDir = System.IO.Path.Combine(scratchRoot, "hot-dlls");
    System.IO.Directory.CreateDirectory(hotDir);
    var hotDllPath = System.IO.Path.Combine(hotDir, "HotProbeLib.dll");

    System.Action<string> emitProbeDll = sourceCode =>
    {
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(sourceCode);
        var corlibRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "HotProbeLib",
            new[] { tree },
            new[] { corlibRef },
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using var fs = new System.IO.FileStream(hotDllPath, System.IO.FileMode.Create, System.IO.FileAccess.Write);
        var emitRes = comp.Emit(fs);
        if (!emitRes.Success)
        {
            throw new System.Exception("Failed to emit fixture DLL");
        }
    };

    emitProbeDll("namespace HotProbeNs { public static class Probe { public static int V1() => 11; } }");
    System.IO.File.SetLastWriteTimeUtc(hotDllPath, System.DateTime.UtcNow.AddSeconds(-10));

    var epochBeforeHot = getCacheEpoch();
    var disposedBeforeHot = getDisposedMetadataCount();
    var runtimeCompilerV1 = new Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler(hotDir);
    var v1Res = runtimeCompilerV1.Compile("HotProbeNs.Probe.V1()");
    if (v1Res.assemblyBytes == null)
    {
        throw new System.Exception("Hot V1 compile failed: " + v1Res.errorMsg);
    }

    // Overwrite same path with new length & timestamp exposing V2()
    emitProbeDll("namespace HotProbeNs { public static class Probe { public static int V2() => 22; public static string Padding => \"extra-metadata-bytes\"; } }");
    System.IO.File.SetLastWriteTimeUtc(hotDllPath, System.DateTime.UtcNow);

    var runtimeCompilerV2 = new Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler(hotDir);
    var v2Res = runtimeCompilerV2.Compile("HotProbeNs.Probe.V2()");
    if (v2Res.assemblyBytes == null)
    {
        throw new System.Exception("Hot V2 compile did not see overwritten DLL: " + v2Res.errorMsg);
    }
    if (getCacheEpoch() <= epochBeforeHot)
    {
        throw new System.Exception("CacheEpoch did not advance after DLL overwrite");
    }

    // Disposing V1 must deterministically dispose the retired V1 AssemblyMetadata native PE block.
    runtimeCompilerV1.Dispose();
    if (getDisposedMetadataCount() <= disposedBeforeHot)
    {
        throw new System.Exception("Retired V1 AssemblyMetadata was not deterministically disposed after V1 compiler Dispose()");
    }
    runtimeCompilerV2.Dispose();

    // 6. Multi-threaded CompilerBorrowScope concurrency vs simultaneous main-thread EvictIdleSessions & ResetSessionState
    Zh1Zh1.CSharpConsole.Editor.Compiler.BaseREPLCompiler retiredInFlightCompiler;
    using (var pinnedScope = (System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { "in-flight", editorFactory }))
    {
        retiredInFlightCompiler = (Zh1Zh1.CSharpConsole.Editor.Compiler.BaseREPLCompiler)
            pinnedScope.GetType().GetProperty("Compiler", anyInstance).GetValue(pinnedScope);

        evictIdleMethod.Invoke(isolatedRegistry, new object[] { -1.0 });
        clearAllMethod.Invoke(isolatedRegistry, null);

        var inflightCompile = retiredInFlightCompiler.Compile("int concurrentSafe = 99; concurrentSafe", null, null);
        if (inflightCompile.assemblyBytes == null)
        {
            throw new System.Exception("In-flight borrowed compiler failed during concurrent ClearAll: " + inflightCompile.errorMsg);
        }

        var completions = retiredInFlightCompiler.GetCompletions("concurrentSafe.", "concurrentSafe.".Length, "", "");
        if (completions == null || completions.Count == 0)
        {
            throw new System.Exception("In-flight GetCompletions failed during concurrent ClearAll");
        }
    }

    var threwAfterRelease = false;
    try
    {
        retiredInFlightCompiler.Compile("1 + 1", null, null);
    }
    catch (System.ObjectDisposedException)
    {
        threwAfterRelease = true;
    }
    if (!threwAfterRelease)
    {
        throw new System.Exception("Retired compiler was not deterministically disposed on borrow scope exit");
    }

    var bgErrors = new System.Collections.Concurrent.ConcurrentQueue<System.Exception>();
    var workerTasks = new System.Threading.Tasks.Task[4];
    for (var w = 0; w < workerTasks.Length; w++)
    {
        var workerIndex = w;
        workerTasks[w] = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                for (var iter = 0; iter < 6; iter++)
                {
                    var sid = "race-" + (workerIndex % 2);
                    using var lease = (System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { sid, editorFactory });
                    var comp = (Zh1Zh1.CSharpConsole.Editor.Compiler.BaseREPLCompiler)
                        lease.GetType().GetProperty("Compiler", anyInstance).GetValue(lease);
                    var cr = comp.Compile($"int v_{iter} = {iter}; v_{iter}", null, null);
                    if (cr.assemblyBytes == null)
                    {
                        throw new System.Exception("Concurrent worker compile failed: " + cr.errorMsg);
                    }
                    var items = comp.GetCompletions("System.String.", "System.String.".Length, "", "");
                    if (items == null || items.Count == 0)
                    {
                        throw new System.Exception("Concurrent worker completion returned empty");
                    }
                }
            }
            catch (System.Exception ex)
            {
                bgErrors.Enqueue(ex);
            }
        });
    }

    for (var round = 0; round < 24; round++)
    {
        evictIdleMethod.Invoke(isolatedRegistry, new object[] { -1.0 });
        resetSessionMethod.Invoke(isolatedRegistry, new object[] { "race-" + (round % 2) });
        System.Threading.Thread.Sleep(2);
    }

    System.Threading.Tasks.Task.WaitAll(workerTasks);
    if (!bgErrors.IsEmpty)
    {
        bgErrors.TryDequeue(out var firstBgError);
        throw new System.Exception("Concurrent borrow vs eviction race threw exception", firstBgError);
    }
    clearAllMethod.Invoke(isolatedRegistry, null);

    // 5. Full teardown retires all seed & metadata table residency references back to baseline
    clearSeedCache();
    clearMetaCache();
    if (getCachedSeedCount() != 0 || getCachedEntryCount() != 0 || getActiveMetadataCount() != baselinePinnedMetadataCount)
    {
        throw new System.Exception(
            $"Cache residue after full retirement: seeds={getCachedSeedCount()}, cached={getCachedEntryCount()}, " +
            $"active={getActiveMetadataCount()} (expected baseline {baselinePinnedMetadataCount})");
    }

    passSummary =
        $"PASS: 50-session sharing ({singleSetCount} DLLs), LRU<=32 & idle eviction, " +
        $"100x ephemeral ({avgBytesPerEphemeral / 1024.0:F1} KiB/call), hot-DLL overwrite retire/dispose, " +
        "multi-thread borrow vs eviction race safety, and zero-residue teardown";
}
finally
{
    if (System.IO.Directory.Exists(scratchRoot))
    {
        try { System.IO.Directory.Delete(scratchRoot, true); } catch { }
    }
}
passSummary
