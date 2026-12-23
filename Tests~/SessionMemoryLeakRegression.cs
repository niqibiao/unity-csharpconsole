// Run as an Editor REPL submission. Uses an isolated registry and scratch fixtures under Temp/.
var editorAsm = typeof(Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler).Assembly;
var runtimeAsm = typeof(Zh1Zh1.CSharpConsole.Service.ConsoleHttpService).Assembly;
var anyStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
var anyInstance = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
var cacheType = editorAsm.GetType("Zh1Zh1.CSharpConsole.Editor.Compiler.SharedMetadataReferenceCache");
var seedCacheType = editorAsm.GetType("Zh1Zh1.CSharpConsole.Editor.Compiler.StatelessSeedCache");
var registryType = runtimeAsm.GetType("Zh1Zh1.CSharpConsole.Service.Internal.ReplServiceRegistry");
if (cacheType == null || seedCacheType == null || registryType == null) throw new System.Exception("Expected cache or registry types not found");
System.Func<int> getActiveMetadataCount = () => (int)cacheType.GetProperty("ActiveMetadataCount", anyStatic).GetValue(null);
System.Func<int> getCachedEntryCount = () => (int)cacheType.GetProperty("CachedEntryCount", anyStatic).GetValue(null);
System.Func<int> getDisposedMetadataCount = () => (int)cacheType.GetProperty("TotalDisposedMetadataCount", anyStatic).GetValue(null);
System.Func<long> getCacheEpoch = () => (long)cacheType.GetProperty("CurrentEpoch", anyStatic).GetValue(null);
System.Func<int> getCachedSeedCount = () => (int)seedCacheType.GetProperty("CachedSeedCount", anyStatic).GetValue(null);
System.Action clearMetaCache = () => cacheType.GetMethod("ClearAndRetireAll", anyStatic).Invoke(null, null);
System.Action clearSeedCache = () => seedCacheType.GetMethod("ClearAll", anyStatic).Invoke(null, null);
var scratchRoot = System.IO.Path.GetFullPath("Temp/CSharpConsole/AgentScratch/mem-leak-reg-" + System.Guid.NewGuid().ToString("N"));
System.IO.Directory.CreateDirectory(scratchRoot);
var singleSetCount = 0;
var avgBytesPerStatefulSub0 = 0.0;
var avgBytesPerEphemeral = 0.0;
try {
    if (Zh1Zh1.CSharpConsole.Service.ConsoleServiceConfig.SessionIdleTimeoutSeconds != 21600.0
        || Zh1Zh1.CSharpConsole.Service.ConsoleServiceConfig.MaxRetainedSessions != 1024)
        throw new System.Exception("Unexpected ConsoleServiceConfig defaults: "
            + Zh1Zh1.CSharpConsole.Service.ConsoleServiceConfig.SessionIdleTimeoutSeconds + "/"
            + Zh1Zh1.CSharpConsole.Service.ConsoleServiceConfig.MaxRetainedSessions);
    var defaultIdleConst = (double)registryType.GetField("DEFAULT_IDLE_TIMEOUT_SECONDS", anyStatic).GetRawConstantValue();
    var defaultMaxConst = (int)registryType.GetField("DEFAULT_MAX_SESSIONS", anyStatic).GetRawConstantValue();
    if (defaultIdleConst != 21600.0 || defaultMaxConst != 1024)
        throw new System.Exception("Unexpected ReplServiceRegistry constants: " + defaultIdleConst + "/" + defaultMaxConst);
    var onClearField = typeof(Zh1Zh1.CSharpConsole.Service.ConsoleHttpService).GetField("s_OnClearSessionCaches", anyStatic);
    if (onClearField == null || onClearField.GetValue(null) == null)
        throw new System.Exception("ConsoleHttpService.s_OnClearSessionCaches was not registered by EditorInitializer");

    clearSeedCache();
    clearMetaCache();
    var baselinePinnedMetadataCount = getActiveMetadataCount();
    if (getCachedEntryCount() != 0 || getCachedSeedCount() != 0)
        throw new System.Exception("Cache residency did not clear to 0 before regression run");

    var statefulSessionBatch = 55;
    var compilers = new System.Collections.Generic.List<Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler>(statefulSessionBatch);
    var firstCompiler = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();
    compilers.Add(firstCompiler);
    var firstCompile = firstCompiler.Compile("int sharedProbe = 40; sharedProbe");
    if (firstCompile.assemblyBytes == null) throw new System.Exception("Initial compile failed: " + firstCompile.errorMsg);
    singleSetCount = getCachedEntryCount();
    var expectedActiveDuringBatch = baselinePinnedMetadataCount + singleSetCount;
    if (singleSetCount <= 10) throw new System.Exception("Unexpectedly small reference set: " + singleSetCount);

    var statefulAllocBefore = System.GC.GetAllocatedBytesForCurrentThread();
    for (var i = 1; i < statefulSessionBatch; i++) {
        var c = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();
        compilers.Add(c);
        var r = c.Compile("int s_" + i + " = " + i + "; s_" + i + " + 1");
        if (r.assemblyBytes == null) throw new System.Exception("Session " + i + " compile failed: " + r.errorMsg);
    }
    var statefulAllocAfter = System.GC.GetAllocatedBytesForCurrentThread();
    avgBytesPerStatefulSub0 = (statefulAllocAfter - statefulAllocBefore) / (double)(statefulSessionBatch - 1);
    if (getCachedEntryCount() != singleSetCount || getActiveMetadataCount() != expectedActiveDuringBatch)
        throw new System.Exception("AssemblyMetadata leaked across sessions: cached=" + getCachedEntryCount() + ", active=" + getActiveMetadataCount());
    if (avgBytesPerStatefulSub0 >= 1024.0 * 1024.0)
        throw new System.Exception("Stateful Submission#0 ReferenceManager reuse regression: " + (avgBytesPerStatefulSub0 / 1024.0) + " KiB/session");

    using (var chainExec = new Zh1Zh1.CSharpConsole.Executor.REPLExecutor()) {
        var sub0Val = chainExec.ExecuteAsync(firstCompile.assemblyBytes, firstCompile.scriptClass).GetAwaiter().GetResult();
        var secondCompile = firstCompiler.Compile("sharedProbe + 2");
        if (secondCompile.assemblyBytes == null) throw new System.Exception("Stateful Submission#1 compile failed: " + secondCompile.errorMsg);
        var sub1Val = chainExec.ExecuteAsync(secondCompile.assemblyBytes, secondCompile.scriptClass).GetAwaiter().GetResult();
        if ((sub0Val == null ? "" : sub0Val.ToString()) != "40" || (sub1Val == null ? "" : sub1Val.ToString()) != "42")
            throw new System.Exception("Stateful Submission#0->#1 execution mismatch: " + sub0Val + "/" + sub1Val);
    }
    for (var i = 0; i < compilers.Count; i++)
        compilers[i].Dispose();
    compilers.Clear();

    var execCapacityProp = typeof(Zh1Zh1.CSharpConsole.Executor.REPLExecutor).GetProperty("CurrentSubmissionCapacity", anyInstance);
    var execArrayField = typeof(Zh1Zh1.CSharpConsole.Executor.REPLExecutor).GetField("m_SubmissionArray", anyInstance);
    if (execCapacityProp == null || execArrayField == null) throw new System.Exception("REPLExecutor capacity reflection targets missing");
    var lazyExec = new Zh1Zh1.CSharpConsole.Executor.REPLExecutor();
    if ((int)execCapacityProp.GetValue(lazyExec) != 8)
        throw new System.Exception("REPLExecutor did not start at 8 slots: " + execCapacityProp.GetValue(lazyExec));
    byte[] probeBytes = null;
    string probeClass = null;
    using (var lazyCompiler = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler()) {
        for (var step = 0; step <= 15; step++) {
            var code = step == 0 ? "int lazyAnchor = 100; lazyAnchor" : "lazyAnchor + " + step;
            var compiled = lazyCompiler.Compile(code);
            if (compiled.assemblyBytes == null) throw new System.Exception("Lazy executor step " + step + " compile failed: " + compiled.errorMsg);
            probeBytes = compiled.assemblyBytes;
            probeClass = compiled.scriptClass;
            var val = lazyExec.ExecuteAsync(probeBytes, probeClass).GetAwaiter().GetResult();
            if ((val == null ? "" : val.ToString()) != (100 + step).ToString())
                throw new System.Exception("Lazy executor step " + step + " returned " + val);
            var cap = (int)execCapacityProp.GetValue(lazyExec);
            var expectedCap = step < 7 ? 8 : (step < 15 ? 16 : 32);
            if (cap != expectedCap)
                throw new System.Exception("Lazy executor capacity at step " + step + ": got " + cap + ", expected " + expectedCap);
        }
    }
    lazyExec.Dispose();
    if (execArrayField.GetValue(lazyExec) != null || (int)execCapacityProp.GetValue(lazyExec) != 0)
        throw new System.Exception("REPLExecutor.Dispose() did not clear and null m_SubmissionArray");
    var threwExecDisposed = false;
    try { lazyExec.ExecuteAsync(probeBytes, probeClass).GetAwaiter().GetResult(); }
    catch (System.ObjectDisposedException) { threwExecDisposed = true; }
    if (!threwExecDisposed) throw new System.Exception("Disposed REPLExecutor.ExecuteAsync did not throw ObjectDisposedException");

    var isolatedRegistry = System.Activator.CreateInstance(registryType, anyInstance, null, new object[] { 32, 1800.0 }, null);
    var borrowEditorMethod = registryType.GetMethod("BorrowEditorREPLCompiler", anyInstance);
    var useRuntimeSetMethod = registryType.GetMethod("UseRuntimeCompileSet", anyInstance);
    var resetSessionMethod = registryType.GetMethod("ResetSessionState", anyInstance);
    var evictIdleMethod = registryType.GetMethod("EvictIdleSessions", anyInstance);
    var clearAllMethod = registryType.GetMethod("ClearAll", anyInstance);
    var listSessionsMethod = registryType.GetMethod("ListSessions", anyInstance);
    System.Func<int> getRegSessions = () => (int)registryType.GetProperty("SessionCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<int> getRegCompilers = () => (int)registryType.GetProperty("CompilerSlotCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<int> getRegRuntimeSets = () => (int)registryType.GetProperty("RuntimeCompileSetCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<int> getRegBuildGuids = () => (int)registryType.GetProperty("RuntimeBuildGuidCount", anyInstance).GetValue(isolatedRegistry);
    System.Func<Zh1Zh1.CSharpConsole.Interface.IREPLCompiler> editorFactory = () => new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();

    using ((System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { "", editorFactory })) { }
    var listedWithEmpty = (System.Collections.ICollection)listSessionsMethod.Invoke(isolatedRegistry, null);
    if (getRegSessions() != 1 || listedWithEmpty.Count != 0)
        throw new System.Exception("Empty session tracking/listing mismatch: " + getRegSessions() + "/" + listedWithEmpty.Count);
    resetSessionMethod.Invoke(isolatedRegistry, new object[] { null });
    if (getRegSessions() != 0 || getRegCompilers() != 0)
        throw new System.Exception("ResetSessionState(null) did not clear empty session");

    for (var i = 0; i < 50; i++) {
        var sid = "lru-" + i;
        useRuntimeSetMethod.Invoke(isolatedRegistry, new object[] { sid, "", System.Guid.NewGuid().ToString("N") });
        using (var scope = (System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { sid, editorFactory })) {
            var comp = (Zh1Zh1.CSharpConsole.Interface.IREPLCompiler)scope.GetType().GetProperty("Compiler", anyInstance).GetValue(scope);
            var res = comp.Compile("1 + 1", null, null);
            if (res.assemblyBytes == null) throw new System.Exception("LRU compile failed: " + res.errorMsg);
        }
    }
    if (getRegCompilers() > 32 || getRegSessions() > 32 || getRegRuntimeSets() > 32 || getRegBuildGuids() > 32)
        throw new System.Exception("LRU bound exceeded: sessions=" + getRegSessions() + ", compilers=" + getRegCompilers());
    var evicted = (int)evictIdleMethod.Invoke(isolatedRegistry, new object[] { -1.0 });
    if (evicted != 32 || getRegCompilers() != 0 || getRegSessions() != 0 || getRegRuntimeSets() != 0 || getRegBuildGuids() != 0)
        throw new System.Exception("EvictIdleSessions(-1) left residue: evicted=" + evicted + ", sessions=" + getRegSessions());

    var burstLeases = new System.Collections.Generic.List<System.IDisposable>(40);
    for (var i = 0; i < 40; i++)
        burstLeases.Add((System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { "burst-" + i, editorFactory }));
    if (getRegSessions() != 40 || getRegCompilers() != 40)
        throw new System.Exception("Expected 40 pinned sessions during burst, got " + getRegSessions() + "/" + getRegCompilers());
    for (var i = 0; i < burstLeases.Count; i++)
        burstLeases[i].Dispose();
    burstLeases.Clear();
    if (getRegSessions() != 32 || getRegCompilers() != 32)
        throw new System.Exception("Registry did not shrink back to 32 after burst leases released: " + getRegSessions() + "/" + getRegCompilers());
    clearAllMethod.Invoke(isolatedRegistry, null);

    var warmupEditor = Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler.CompileStateless("21 * 2");
    if (warmupEditor.assemblyBytes == null) throw new System.Exception("Warmup Editor stateless compile failed: " + warmupEditor.errorMsg);
    var warmupVal = Zh1Zh1.CSharpConsole.Executor.REPLExecutor.ExecuteEphemeralAsync(warmupEditor.assemblyBytes, warmupEditor.scriptClass).GetAwaiter().GetResult();
    if ((warmupVal == null ? "" : warmupVal.ToString()) != "42")
        throw new System.Exception("ExecuteEphemeralAsync returned unexpected value: " + warmupVal);
    var warmupRuntime = Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless("", "19 + 23");
    if (warmupRuntime.assemblyBytes == null) throw new System.Exception("Warmup Runtime stateless compile failed: " + warmupRuntime.errorMsg);

    var allocBefore = System.GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 100; i++) {
        var ep = (i % 2 == 0)
            ? Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler.CompileStateless("1000 + " + i)
            : Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless("", "2000 + " + i);
        if (ep.assemblyBytes == null) throw new System.Exception("Ephemeral #" + i + " failed: " + ep.errorMsg);
    }
    var allocAfter = System.GC.GetAllocatedBytesForCurrentThread();
    avgBytesPerEphemeral = (allocAfter - allocBefore) / 100.0;
    if (getRegSessions() != 0 || getRegCompilers() != 0)
        throw new System.Exception("Stateless ephemeral compilation polluted ReplServiceRegistry");
    if (avgBytesPerEphemeral >= 1024.0 * 1024.0)
        throw new System.Exception("Stateless ReferenceManager reuse regression: " + (avgBytesPerEphemeral / 1024.0) + " KiB/call");

    var unsafeStateless = Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler.CompileStateless("System.Runtime.CompilerServices.Unsafe.SizeOf<int>()");
    if (unsafeStateless.assemblyBytes == null)
        throw new System.Exception("Stateless System.Runtime.CompilerServices.Unsafe compile failed: " + unsafeStateless.errorMsg);
    var unsafeIntSize = Zh1Zh1.CSharpConsole.Executor.REPLExecutor.ExecuteEphemeralAsync(unsafeStateless.assemblyBytes, unsafeStateless.scriptClass).GetAwaiter().GetResult();
    if ((unsafeIntSize == null ? "" : unsafeIntSize.ToString()) != "4")
        throw new System.Exception("Unexpected Unsafe.SizeOf<int>() result: " + unsafeIntSize);
    using (var unsafeStateful = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler()) {
        var unsafeShort = unsafeStateful.Compile("Unsafe.SizeOf<long>()", null, "using System.Runtime.CompilerServices;");
        if (unsafeShort.assemblyBytes == null) throw new System.Exception("Stateful short 'Unsafe.' compile failed: " + unsafeShort.errorMsg);
        var unsafeLongSize = Zh1Zh1.CSharpConsole.Executor.REPLExecutor.ExecuteEphemeralAsync(unsafeShort.assemblyBytes, unsafeShort.scriptClass).GetAwaiter().GetResult();
        if ((unsafeLongSize == null ? "" : unsafeLongSize.ToString()) != "8")
            throw new System.Exception("Unexpected Unsafe.SizeOf<long>() result: " + unsafeLongSize);
    }

    var hotDir = System.IO.Path.Combine(scratchRoot, "hot-dlls");
    System.IO.Directory.CreateDirectory(hotDir);
    var hotDllPath = System.IO.Path.Combine(hotDir, "HotProbeLib.dll");
    System.Action<string> emitProbeDll = sourceCode => {
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(sourceCode);
        var corlibRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "HotProbeLib",
            new[] { tree },
            new[] { corlibRef },
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using (var fs = new System.IO.FileStream(hotDllPath, System.IO.FileMode.Create, System.IO.FileAccess.Write)) {
            var emitRes = comp.Emit(fs);
            if (!emitRes.Success) throw new System.Exception("Failed to emit fixture DLL");
        }
    };
    emitProbeDll("namespace HotProbeNs { public static class Probe { public static int V1() => 11; } }");
    System.IO.File.SetLastWriteTimeUtc(hotDllPath, System.DateTime.UtcNow.AddSeconds(-10));
    var epochBeforeHot = getCacheEpoch();
    var disposedBeforeHot = getDisposedMetadataCount();
    var runtimeCompilerV1 = new Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler(hotDir);
    var v1Res = runtimeCompilerV1.Compile("HotProbeNs.Probe.V1()");
    if (v1Res.assemblyBytes == null) throw new System.Exception("Hot V1 compile failed: " + v1Res.errorMsg);

    emitProbeDll("namespace HotProbeNs { public static class Probe { public static int V2() => 22; public static string Padding => \"extra-metadata-bytes\"; } }");
    System.IO.File.SetLastWriteTimeUtc(hotDllPath, System.DateTime.UtcNow);
    var runtimeCompilerV2 = new Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler(hotDir);
    var v2Res = runtimeCompilerV2.Compile("HotProbeNs.Probe.V2()");
    if (v2Res.assemblyBytes == null) throw new System.Exception("Hot V2 compile did not see overwritten DLL: " + v2Res.errorMsg);
    if (getCacheEpoch() <= epochBeforeHot) throw new System.Exception("CacheEpoch did not advance after DLL overwrite");
    runtimeCompilerV1.Dispose();
    if (getDisposedMetadataCount() <= disposedBeforeHot)
        throw new System.Exception("Retired V1 AssemblyMetadata was not deterministically disposed after V1 compiler Dispose()");
    runtimeCompilerV2.Dispose();

    Zh1Zh1.CSharpConsole.Editor.Compiler.BaseREPLCompiler retiredInFlightCompiler;
    using (var pinnedScope = (System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { "in-flight", editorFactory })) {
        retiredInFlightCompiler = (Zh1Zh1.CSharpConsole.Editor.Compiler.BaseREPLCompiler)pinnedScope.GetType().GetProperty("Compiler", anyInstance).GetValue(pinnedScope);
        evictIdleMethod.Invoke(isolatedRegistry, new object[] { -1.0 });
        clearAllMethod.Invoke(isolatedRegistry, null);
        var inflightCompile = retiredInFlightCompiler.Compile("int concurrentSafe = 99; concurrentSafe", null, null);
        if (inflightCompile.assemblyBytes == null)
            throw new System.Exception("In-flight borrowed compiler failed during concurrent ClearAll: " + inflightCompile.errorMsg);
        var completions = retiredInFlightCompiler.GetCompletions("concurrentSafe.", "concurrentSafe.".Length, "", "");
        if (completions == null || completions.Count == 0)
            throw new System.Exception("In-flight GetCompletions failed during concurrent ClearAll");
    }
    var threwAfterRelease = false;
    try { retiredInFlightCompiler.Compile("1 + 1", null, null); }
    catch (System.ObjectDisposedException) { threwAfterRelease = true; }
    if (!threwAfterRelease) throw new System.Exception("Retired compiler was not deterministically disposed on borrow scope exit");

    var bgErrors = new System.Collections.Concurrent.ConcurrentQueue<System.Exception>();
    var workerTasks = new System.Threading.Tasks.Task[4];
    for (var w = 0; w < workerTasks.Length; w++) {
        var workerIndex = w;
        workerTasks[w] = System.Threading.Tasks.Task.Run(() => {
            try {
                for (var iter = 0; iter < 6; iter++) {
                    var sid = "race-" + (workerIndex % 2);
                    using (var lease = (System.IDisposable)borrowEditorMethod.Invoke(isolatedRegistry, new object[] { sid, editorFactory })) {
                        var comp = (Zh1Zh1.CSharpConsole.Editor.Compiler.BaseREPLCompiler)lease.GetType().GetProperty("Compiler", anyInstance).GetValue(lease);
                        var cr = comp.Compile("int v_" + iter + " = " + iter + "; v_" + iter, null, null);
                        if (cr.assemblyBytes == null) throw new System.Exception("Concurrent worker compile failed: " + cr.errorMsg);
                        var items = comp.GetCompletions("System.String.", "System.String.".Length, "", "");
                        if (items == null || items.Count == 0) throw new System.Exception("Concurrent worker completion returned empty");
                    }
                }
            } catch (System.Exception ex) {
                bgErrors.Enqueue(ex);
            }
        });
    }
    for (var round = 0; round < 24; round++) {
        evictIdleMethod.Invoke(isolatedRegistry, new object[] { -1.0 });
        resetSessionMethod.Invoke(isolatedRegistry, new object[] { "race-" + (round % 2) });
        System.Threading.Thread.Sleep(2);
    }
    System.Threading.Tasks.Task.WaitAll(workerTasks);
    if (!bgErrors.IsEmpty) {
        System.Exception firstBgError;
        bgErrors.TryDequeue(out firstBgError);
        throw new System.Exception("Concurrent borrow vs eviction race threw exception", firstBgError);
    }
    clearAllMethod.Invoke(isolatedRegistry, null);

    var chainSurvivalCompiler = new Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler();
    var chainSub0 = chainSurvivalCompiler.Compile("int keepAcrossClear = 77; keepAcrossClear");
    if (chainSub0.assemblyBytes == null) throw new System.Exception("Chain survival Sub#0 failed: " + chainSub0.errorMsg);
    clearSeedCache();
    clearMetaCache();
    var disposedBeforeChainSub1 = getDisposedMetadataCount();
    var chainSub1 = chainSurvivalCompiler.Compile("keepAcrossClear + 3");
    if (chainSub1.assemblyBytes == null) throw new System.Exception("Chain survival Sub#1 failed after cache clear: " + chainSub1.errorMsg);
    if (getDisposedMetadataCount() != disposedBeforeChainSub1)
        throw new System.Exception("Stateful compiler prematurely disposed prior AssemblyMetadata on Submission#1");
    using (var survivalExec = new Zh1Zh1.CSharpConsole.Executor.REPLExecutor()) {
        var sv0 = survivalExec.ExecuteAsync(chainSub0.assemblyBytes, chainSub0.scriptClass).GetAwaiter().GetResult();
        var sv1 = survivalExec.ExecuteAsync(chainSub1.assemblyBytes, chainSub1.scriptClass).GetAwaiter().GetResult();
        if ((sv0 == null ? "" : sv0.ToString()) != "77" || (sv1 == null ? "" : sv1.ToString()) != "80")
            throw new System.Exception("Chain survival execution mismatch: " + sv0 + "/" + sv1);
    }
    chainSurvivalCompiler.Dispose();
    if (getDisposedMetadataCount() <= disposedBeforeChainSub1)
        throw new System.Exception("Chain survival compiler did not release held metadata on Dispose()");

    var inflightExec = new Zh1Zh1.CSharpConsole.Executor.REPLExecutor();
    var asyncCompiled = Zh1Zh1.CSharpConsole.Editor.Compiler.EditorREPLCompiler.CompileStateless("await System.Threading.Tasks.Task.Delay(40); return 99;");
    if (asyncCompiled.assemblyBytes == null) throw new System.Exception("In-flight async compile failed: " + asyncCompiled.errorMsg);
    var inflightExecVal = System.Threading.Tasks.Task.Run(() => {
        var inflightExecTask = inflightExec.ExecuteAsync(asyncCompiled.assemblyBytes, asyncCompiled.scriptClass);
        inflightExec.Dispose();
        var threwWhileDisposed = false;
        try { inflightExec.ExecuteAsync(asyncCompiled.assemblyBytes, asyncCompiled.scriptClass).GetAwaiter().GetResult(); }
        catch (System.ObjectDisposedException) { threwWhileDisposed = true; }
        if (!threwWhileDisposed) throw new System.Exception("Disposed REPLExecutor accepted new work during deferred dispose");
        return inflightExecTask.GetAwaiter().GetResult();
    }).GetAwaiter().GetResult();
    if ((inflightExecVal == null ? "" : inflightExecVal.ToString()) != "99")
        throw new System.Exception("Deferred REPLExecutor.Dispose() corrupted in-flight async execution: " + inflightExecVal);
    if (execArrayField.GetValue(inflightExec) != null || (int)execCapacityProp.GetValue(inflightExec) != 0)
        throw new System.Exception("Deferred REPLExecutor.Dispose() did not clean submission array after in-flight completion");

    var editorSideRegistry = System.Activator.CreateInstance(registryType, anyInstance, null, new object[] { 2, 21600.0 }, null);
    var playerSideRegistry = System.Activator.CreateInstance(registryType, anyInstance, null, new object[] { 2, 21600.0 }, null);
    var borrowRuntimeMethod = registryType.GetMethod("BorrowRuntimeREPLCompiler", anyInstance);
    var tryAcquireExecMethod = registryType.GetMethod("TryAcquireRuntimeExecutorForSubmission", anyInstance);
    var recordExecMethod = registryType.GetMethod("RecordRuntimeSubmissionExecuted", anyInstance);
    var invalidateGenMethod = registryType.GetMethod("InvalidateRuntimeCompilerGeneration", anyInstance);
    var hasCompilerMethod = registryType.GetMethod("HasCompilerForSession", anyInstance);
    var hasExecutorMethod = registryType.GetMethod("HasExecutorForSession", anyInstance);
    var envelopeFactoryType = runtimeAsm.GetType("Zh1Zh1.CSharpConsole.Service.Internal.HttpEnvelopeFactory");
    var envelopeFactory = System.Activator.CreateInstance(envelopeFactoryType);
    var createTextEnvelopeMethod = envelopeFactoryType.GetMethod("CreateTextEnvelope", anyInstance);
    var httpServiceType = typeof(Zh1Zh1.CSharpConsole.Service.ConsoleHttpService);
    var resolveSubIdMethod = httpServiceType.GetMethod("ResolveRuntimeSubmissionId", anyStatic);
    var parseExecuteRespMethod = httpServiceType.GetMethod("ParseExecuteResponse", anyStatic);
    var createExpiredEnvMethod = httpServiceType.GetMethod("CreateSessionExpiredEnvelope", anyStatic);
    var buildCompileEnvMethod = httpServiceType.GetMethod("BuildRuntimeCompileEnvelope", anyStatic);
    var executeReqType = runtimeAsm.GetType("Zh1Zh1.CSharpConsole.Service.ExecuteREPLRequest");
    var expectedErrorCode = (string)registryType.GetField("SESSION_EXPIRED_ERROR_CODE", anyStatic).GetRawConstantValue();
    System.Func<string, Zh1Zh1.CSharpConsole.Interface.IREPLCompiler> runtimeFactory = path => new Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler(path);
    System.Func<Zh1Zh1.CSharpConsole.Interface.IREPLExecutor> execFactory = () => new Zh1Zh1.CSharpConsole.Executor.REPLExecutor();
    System.Func<string, string, (byte[] bytes, string cls, string gen, int subId)> compileRuntime = (sid, code) => {
        using (var lease = (System.IDisposable)borrowRuntimeMethod.Invoke(editorSideRegistry, new object[] { sid, "", runtimeFactory })) {
            var comp = (Zh1Zh1.CSharpConsole.Interface.IREPLCompiler)lease.GetType().GetProperty("Compiler", anyInstance).GetValue(lease);
            var gen = (string)lease.GetType().GetProperty("SessionGeneration", anyInstance).GetValue(lease);
            var cr = comp.Compile(code, null, null);
            if (cr.assemblyBytes == null) throw new System.Exception("Dual-end compile failed for " + sid + ": " + cr.errorMsg);
            var suffix = cr.scriptClass.Substring(cr.scriptClass.LastIndexOf('_') + 1);
            return (cr.assemblyBytes, cr.scriptClass, gen, int.Parse(suffix));
        }
    };
    System.Func<string, string, int, byte[], string, (bool expired, string text)> runOnPlayer = (sid, gen, subId, bytes, cls) => {
        var args = new object[] { sid, gen, subId, execFactory, null, null };
        var acquired = (bool)tryAcquireExecMethod.Invoke(playerSideRegistry, args);
        if (!acquired) return (true, (string)args[5]);
        var execSlot = args[4];
        var execObj = (Zh1Zh1.CSharpConsole.Interface.IREPLExecutor)execSlot.GetType().GetField("Executor").GetValue(execSlot);
        var val = execObj.ExecuteAsync(bytes, cls).GetAwaiter().GetResult();
        recordExecMethod.Invoke(playerSideRegistry, new object[] { execSlot, subId });
        return (false, val == null ? "" : val.ToString());
    };
    System.Func<string, string, bool, string, string, (bool ok, string type, string errorCode, string text)> roundTripCompileEnv = (sid, gen, isEph, notice, playerEnvJson) => {
        var parsedResp = parseExecuteRespMethod.Invoke(null, new object[] { playerEnvJson });
        var finalEnv = buildCompileEnvMethod.Invoke(null, new object[] { editorSideRegistry, sid, gen, isEph, notice, parsedResp });
        var okVal = (bool)finalEnv.GetType().GetField("ok").GetValue(finalEnv);
        var typeVal = (string)finalEnv.GetType().GetField("type").GetValue(finalEnv);
        var dataJsonVal = (string)finalEnv.GetType().GetField("dataJson").GetValue(finalEnv);
        var errDataType = runtimeAsm.GetType("Zh1Zh1.CSharpConsole.Service.ExecuteErrorResponseData");
        var dataObj = UnityEngine.JsonUtility.FromJson(dataJsonVal, errDataType);
        return (okVal, typeVal, (string)errDataType.GetField("errorCode").GetValue(dataObj) ?? "", (string)errDataType.GetField("text").GetValue(dataObj) ?? "");
    };
    var a0 = compileRuntime("A", "int divA = 10; divA");
    if (runOnPlayer("A", a0.gen, a0.subId, a0.bytes, a0.cls).expired) throw new System.Exception("Dual-end A Sub#0 failed");
    var b0 = compileRuntime("B", "int divB = 20; divB");
    if (runOnPlayer("B", b0.gen, b0.subId, b0.bytes, b0.cls).expired) throw new System.Exception("Dual-end B Sub#0 failed");
    using ((System.IDisposable)borrowRuntimeMethod.Invoke(editorSideRegistry, new object[] { "A", "", runtimeFactory })) { }
    var c0 = compileRuntime("C", "int divC = 30; divC");
    if (runOnPlayer("C", c0.gen, c0.subId, c0.bytes, c0.cls).expired) throw new System.Exception("Dual-end C Sub#0 failed");
    var a1 = compileRuntime("A", "divA + 5");
    var a1Res = runOnPlayer("A", a1.gen, a1.subId, a1.bytes, a1.cls);
    if (!a1Res.expired || !a1Res.text.Contains("[REPL SESSION EXPIRED]") || a1Res.text.Contains("[C#Console] Execution error:"))
        throw new System.Exception("Player accepted evicted session A Sub#1 or wrong prefix: " + a1Res.text);
    if ((bool)hasExecutorMethod.Invoke(playerSideRegistry, new object[] { "A" }))
        throw new System.Exception("Player created empty executor for expired session A");
    var a1PlayerEnv = createExpiredEnvMethod.Invoke(null, new object[] { a1Res.text, "A" });
    var a1RoundTrip = roundTripCompileEnv("A", a1.gen, false, "[REPL NOTICE]", UnityEngine.JsonUtility.ToJson(a1PlayerEnv));
    if (a1RoundTrip.ok || a1RoundTrip.type != "runtime_error" || a1RoundTrip.errorCode != expectedErrorCode || !a1RoundTrip.text.Contains("[REPL NOTICE]"))
        throw new System.Exception("Structured session_expired envelope round-trip failed: " + a1RoundTrip);
    if ((bool)hasCompilerMethod.Invoke(editorSideRegistry, new object[] { "A" }))
        throw new System.Exception("Editor did not clear mismatched compiler generation for A");
    if ((bool)invalidateGenMethod.Invoke(editorSideRegistry, new object[] { "A", a1.gen }))
        throw new System.Exception("Duplicate old-generation invalidation returned true");
    var aRe0 = compileRuntime("A", "int divA = 100; divA");
    var aRe0Res = runOnPlayer("A", aRe0.gen, aRe0.subId, aRe0.bytes, aRe0.cls);
    var aRe1 = compileRuntime("A", "divA + 7");
    var aRe1Res = runOnPlayer("A", aRe1.gen, aRe1.subId, aRe1.bytes, aRe1.cls);
    if (aRe0Res.expired || aRe1Res.expired || aRe1Res.text != "107")
        throw new System.Exception("Rebuilding session A failed: " + aRe0Res.text + "/" + aRe1Res.text);
    var bRe0 = compileRuntime("B", "int divB = 200; divB");
    var bRe0Res = runOnPlayer("B", bRe0.gen, bRe0.subId, bRe0.bytes, bRe0.cls);
    var bRe1 = compileRuntime("B", "divB + 3");
    var bRe1Res = runOnPlayer("B", bRe1.gen, bRe1.subId, bRe1.bytes, bRe1.cls);
    if (bRe0Res.expired || bRe1Res.expired || bRe1Res.text != "203")
        throw new System.Exception("Rebuilding Editor-evicted session B failed: " + bRe0Res.text + "/" + bRe1Res.text);
    resetSessionMethod.Invoke(editorSideRegistry, new object[] { "A" });
    resetSessionMethod.Invoke(playerSideRegistry, new object[] { "A" });

    var ordinary = compileRuntime("A", "int keep = 7; keep");
    if (runOnPlayer("A", ordinary.gen, ordinary.subId, ordinary.bytes, ordinary.cls).text != "7") throw new System.Exception("Session A setup failed");
    // Ordinary outputs resembling the expired marker must never fail or invalidate.
    foreach (var tricky in new[] {
        "normal [REPL SESSION EXPIRED] note",
        "[REPL SESSION EXPIRED] my ordinary data",
        "a\n\n[REPL SESSION EXPIRED] b",
        "[repl session expired] data"
    }) {
        var trickyEnv = createTextEnvelopeMethod.Invoke(envelopeFactory, new object[] { "execute", tricky, "A" });
        var trickyRt = roundTripCompileEnv("A", ordinary.gen, false, "[REPL NOTICE]", UnityEngine.JsonUtility.ToJson(trickyEnv));
        if (!trickyRt.ok || trickyRt.type != "ok" || trickyRt.errorCode != "" || !(bool)hasCompilerMethod.Invoke(editorSideRegistry, new object[] { "A" }))
            throw new System.Exception("Ordinary output was misclassified as failure: " + tricky + " -> " + trickyRt);
    }
    var litCompiled = compileRuntime("A", "\"[REPL SESSION EXPIRED] my ordinary data\"");
    var litExec = runOnPlayer("A", litCompiled.gen, litCompiled.subId, litCompiled.bytes, litCompiled.cls);
    var litEnv = createTextEnvelopeMethod.Invoke(envelopeFactory, new object[] { "execute", litExec.text, "A" });
    var litRt = roundTripCompileEnv("A", litCompiled.gen, false, "", UnityEngine.JsonUtility.ToJson(litEnv));
    if (litExec.expired || !litRt.ok || litRt.type != "ok" || !(bool)hasCompilerMethod.Invoke(editorSideRegistry, new object[] { "A" }))
        throw new System.Exception("Literal marker output invalidated active session A: " + litRt);

    // Ordinary runtime exception remains a non-expired runtime_error and keeps session usable.
    var err0 = compileRuntime("E", "int divZ = 0; divZ");
    if (runOnPlayer("E", err0.gen, err0.subId, err0.bytes, err0.cls).expired) throw new System.Exception("Session E Sub#0 failed");
    var err1 = compileRuntime("E", "5 / divZ");
    var err1Exec = runOnPlayer("E", err1.gen, err1.subId, err1.bytes, err1.cls);
    var err1Env = createTextEnvelopeMethod.Invoke(envelopeFactory, new object[] { "execute", err1Exec.text, "E" });
    var err1Rt = roundTripCompileEnv("E", err1.gen, false, "", UnityEngine.JsonUtility.ToJson(err1Env));
    if (err1Exec.expired || err1Rt.ok || err1Rt.type != "runtime_error" || err1Rt.errorCode != "" || !(bool)hasCompilerMethod.Invoke(editorSideRegistry, new object[] { "E" }))
        throw new System.Exception("Runtime exception mishandled: " + err1Rt);
    var err2 = compileRuntime("E", "divZ + 8");
    var err2Exec = runOnPlayer("E", err2.gen, err2.subId, err2.bytes, err2.cls);
    if (err2Exec.expired || err2Exec.text != "8")
        throw new System.Exception("Session E could not be reused after runtime exception: " + err2Exec.text);

    // Direct 2.6 payloads omit generation and index; the class name may be unnumbered.
    System.Func<string, int> directId = cls => {
        var json = "{\"packageVersion\":\"2.6.0\",\"uuid\":\"L\",\"reset\":false,\"dllBase64\":\"AAAA\",\"className\":\"" + cls + "\"}";
        var request = UnityEngine.JsonUtility.FromJson(json, executeReqType);
        var name = (string)executeReqType.GetField("className").GetValue(request);
        var id = (int)resolveSubIdMethod.Invoke(null, new object[] { request, name });
        executeReqType.GetField("submissionId").SetValue(request, 0);
        if ((int)resolveSubIdMethod.Invoke(null, new object[] { request, name }) != id)
            throw new System.Exception("Direct submission depended on field initializer: " + name);
        return id;
    };
    var direct0 = compileRuntime("L", "int leg = 5; leg");
    var direct1 = compileRuntime("L", "leg + 4");
    var legId0 = directId(direct0.cls);
    var legId1 = directId(direct1.cls);
    var unnumId = directId("Cls");
    if (legId0 != direct0.subId || legId1 != direct1.subId || unnumId != -1)
        throw new System.Exception("Direct zero-init ResolveRuntimeSubmissionId mismatch: " + legId0 + "/" + legId1 + "/" + unnumId);
    var unnumbered = new object[] { "U", "", unnumId, execFactory, null, null };
    if (!(bool)tryAcquireExecMethod.Invoke(playerSideRegistry, unnumbered)) throw new System.Exception("Unnumbered request rejected");
    var firstSlot = unnumbered[4];
    if (!(bool)tryAcquireExecMethod.Invoke(playerSideRegistry, unnumbered) || !object.ReferenceEquals(firstSlot, unnumbered[4]))
        throw new System.Exception("Unnumbered request replaced the executor");
    if (runOnPlayer("L", "", legId0, direct0.bytes, direct0.cls).expired)
        throw new System.Exception("Direct 2.6 Sub#0 failed");
    var direct1Res = runOnPlayer("L", "", legId1, direct1.bytes, direct1.cls);
    if (direct1Res.expired || direct1Res.text != "9")
        throw new System.Exception("Direct 2.6 Sub#1 reuse failed: " + direct1Res.text);
    resetSessionMethod.Invoke(playerSideRegistry, new object[] { "L" });
    var directExpired = runOnPlayer("L", "", legId1, direct1.bytes, direct1.cls);
    if (!directExpired.expired || !directExpired.text.Contains("[REPL SESSION EXPIRED]"))
        throw new System.Exception("Missing direct payload rejection: " + directExpired.text);

    // Late old-generation submission after reset must never delete the rebuilt new executor.
    var g0 = compileRuntime("G", "int q = 10; q");
    if (runOnPlayer("G", g0.gen, g0.subId, g0.bytes, g0.cls).expired) throw new System.Exception("Session G old Sub#0 failed");
    var gLate = compileRuntime("G", "q + 1");
    resetSessionMethod.Invoke(editorSideRegistry, new object[] { "G" });
    resetSessionMethod.Invoke(playerSideRegistry, new object[] { "G" });
    var gNew0 = compileRuntime("G", "int q = 20; q");
    var gNew0Res = runOnPlayer("G", gNew0.gen, gNew0.subId, gNew0.bytes, gNew0.cls);
    if (gNew0Res.expired || gNew0Res.text != "20")
        throw new System.Exception("Session G rebuilt Sub#0 failed: " + gNew0Res.text);
    var gLateRes = runOnPlayer("G", gLate.gen, gLate.subId, gLate.bytes, gLate.cls);
    if (!gLateRes.expired || !(bool)hasExecutorMethod.Invoke(playerSideRegistry, new object[] { "G" }))
        throw new System.Exception("Late old-generation submission deleted rebuilt executor G");
    var lateEnv = createExpiredEnvMethod.Invoke(null, new object[] { gLateRes.text, "G" });
    if (roundTripCompileEnv("G", gLate.gen, false, "", UnityEngine.JsonUtility.ToJson(lateEnv)).ok)
        throw new System.Exception("Late rejection was treated as success");
    var gNew1 = compileRuntime("G", "q + 2");
    var gNew1Res = runOnPlayer("G", gNew1.gen, gNew1.subId, gNew1.bytes, gNew1.cls);
    if (gNew1Res.expired || gNew1Res.text != "22")
        throw new System.Exception("Session G rebuilt follow-up failed after late old-generation request: " + gNew1Res.text);
    clearAllMethod.Invoke(editorSideRegistry, null);
    clearAllMethod.Invoke(playerSideRegistry, null);

    var seedFaultDir = System.IO.Path.Combine(scratchRoot, "seed-fault");
    System.IO.Directory.CreateDirectory(seedFaultDir);
    var origThrottle = (double)cacheType.GetProperty("StatThrottleSeconds", anyStatic).GetValue(null);
    var enumHookField = seedCacheType.GetField("EnumerateDirectoryDllsForTesting", anyStatic);
    if (enumHookField == null) throw new System.Exception("StatelessSeedCache.EnumerateDirectoryDllsForTesting missing");
    try {
        cacheType.GetProperty("StatThrottleSeconds", anyStatic).SetValue(null, 0.0);
        clearSeedCache();
        clearMetaCache();
        var faultBaselineActive = getActiveMetadataCount();
        foreach (var exFactory in new System.Func<System.Exception>[] {
            () => new System.IO.IOException("injected io fault"),
            () => new System.UnauthorizedAccessException("injected acl fault")
        }) {
            enumHookField.SetValue(null, null);
            var warm = Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless(seedFaultDir, "21 + 21");
            if (warm.assemblyBytes == null) throw new System.Exception("Seed fault warmup failed: " + warm.errorMsg);
            if (getCachedSeedCount() != 1) throw new System.Exception("Expected 1 cached runtime seed before fault injection");
            enumHookField.SetValue(null, new System.Func<string, string[]>(_ => { throw exFactory(); }));
            var threwExpected = false;
            try { Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless(seedFaultDir, "1 + 1"); }
            catch (System.IO.IOException) { threwExpected = true; }
            catch (System.UnauthorizedAccessException) { threwExpected = true; }
            if (!threwExpected) throw new System.Exception("Expected validation exception was swallowed");
            enumHookField.SetValue(null, null);
            if (getCachedSeedCount() != 0) throw new System.Exception("Failed validation did not retire seed slot");
            clearSeedCache();
            clearMetaCache();
            if (getCachedEntryCount() != 0 || getActiveMetadataCount() != faultBaselineActive)
                throw new System.Exception("Metadata borrow leaked after validation exception: active=" + getActiveMetadataCount() + ", baseline=" + faultBaselineActive);
        }

        // Concurrent active borrow remains usable and releases cleanly once without double-free.
        var dispBeforeRace = getDisposedMetadataCount();
        var warm2 = Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless(seedFaultDir, "2 + 2");
        if (warm2.assemblyBytes == null) throw new System.Exception("Seed second warmup failed: " + warm2.errorMsg);
        var seedsDict = (System.Collections.IDictionary)seedCacheType.GetField("s_Seeds", anyStatic).GetValue(null);
        object liveSlot = null;
        foreach (System.Collections.DictionaryEntry de in seedsDict) { liveSlot = de.Value; break; }
        var activeBorrowsField = liveSlot.GetType().GetField("ActiveBorrows");
        activeBorrowsField.SetValue(liveSlot, (int)activeBorrowsField.GetValue(liveSlot) + 1);
        var activeScope = (System.IDisposable)System.Activator.CreateInstance(
            seedCacheType.GetNestedType("SeedBorrowScope", anyStatic | anyInstance),
            new[] { liveSlot });
        try {
            enumHookField.SetValue(null, new System.Func<string, string[]>(_ => { throw new System.IO.IOException("concurrent fault"); }));
            var threwRace = false;
            try { Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler.CompileStateless(seedFaultDir, "3 + 3"); }
            catch (System.IO.IOException) { threwRace = true; }
            if (!threwRace) throw new System.Exception("Concurrent validation fault did not throw");
            enumHookField.SetValue(null, null);
            if ((int)activeBorrowsField.GetValue(liveSlot) != 1)
                throw new System.Exception("ActiveBorrows should be exactly 1 while concurrent scope is held, got " + activeBorrowsField.GetValue(liveSlot));
            if (getDisposedMetadataCount() != dispBeforeRace)
                throw new System.Exception("Underlying leases disposed prematurely while concurrent scope remained active");
        } finally {
            enumHookField.SetValue(null, null);
            activeScope.Dispose();
        }
        var disposedAfterFirstDispose = getDisposedMetadataCount();
        activeScope.Dispose();
        if ((int)activeBorrowsField.GetValue(liveSlot) != 0)
            throw new System.Exception("ActiveBorrows should drop to 0 after scope Dispose(), got " + activeBorrowsField.GetValue(liveSlot));
        liveSlot.GetType().GetMethod("ReleaseUnderlyingLeases").Invoke(liveSlot, null);
        if (getDisposedMetadataCount() != disposedAfterFirstDispose)
            throw new System.Exception("Underlying leases were double-released after redundant Dispose/ReleaseUnderlyingLeases");
        clearSeedCache();
        clearMetaCache();
        if (getCachedEntryCount() != 0 || getActiveMetadataCount() != faultBaselineActive)
            throw new System.Exception("Metadata borrow leaked after concurrent scope released: active=" + getActiveMetadataCount() + ", baseline=" + faultBaselineActive);
    } finally {
        enumHookField.SetValue(null, null);
        cacheType.GetProperty("StatThrottleSeconds", anyStatic).SetValue(null, origThrottle);
    }

    clearSeedCache();
    clearMetaCache();
    if (getCachedSeedCount() != 0 || getCachedEntryCount() != 0 || getActiveMetadataCount() != baselinePinnedMetadataCount)
        throw new System.Exception("Cache residue after full retirement: seeds=" + getCachedSeedCount() + ", cached=" + getCachedEntryCount());
} finally {
    if (System.IO.Directory.Exists(scratchRoot)) {
        try { System.IO.Directory.Delete(scratchRoot, true); } catch { }
    }
}
"PASS: defaults(1024/21600s), 55-session sharing (" + singleSetCount + " DLLs, " + (avgBytesPerStatefulSub0 / 1024.0).ToString("F1") + " KiB/sub0), REPLExecutor lazy 8->16->32 & Dispose, LRU<=32 & burst->32 shrink, 100x ephemeral (" + (avgBytesPerEphemeral / 1024.0).ToString("F1") + " KiB/call), Unsafe auto-plugin, hot-DLL retire/dispose, multi-thread borrow vs eviction race safety, and zero-residue teardown"
