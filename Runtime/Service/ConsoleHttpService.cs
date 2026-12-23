using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Zh1Zh1.CSharpConsole.Interface;
using Zh1Zh1.CSharpConsole.Service.Commands.Routing;
using Zh1Zh1.CSharpConsole.Service.Endpoints;
using Zh1Zh1.CSharpConsole.Service.Internal;
#if UNITY_EDITOR
using System.Net.Http;
using UnityEditor;
using UnityEditor.Compilation;
#endif
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Zh1Zh1.CSharpConsole.Service
{
    public static class ConsoleHttpService
    {
        public const int EDITOR_PORT = 14500;
        public const int PLAYER_PORT = 15500;

        private static Func<IREPLExecutor> s_EditorREPLExecutorGenerator;
        private static Func<IREPLCompiler> s_EditorREPLCompilerGenerator;
        private static Func<IREPLExecutor> s_RuntimeREPLExecutorGenerator;
        private static Func<string, IREPLCompiler> s_RuntimeREPLCompilerGenerator;
        private static Action s_OnClearSessionCaches;
#if UNITY_EDITOR
        private static Func<string, string, string, (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice)> s_StatelessEditorCompiler;
        private static Func<string, string, string, string, (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice)> s_StatelessRuntimeCompiler;
        // Only the Editor forwards requests. Constructing a client in a stripped Mono
        // Player can fail in System.Configuration before the listener even starts.
        private readonly static HttpClient s_HttpClient = new HttpClient() { Timeout = TimeSpan.FromMilliseconds(ConsoleServiceConfig.HttpClientTimeoutMs) };
#endif

        private static HttpListener s_Listener;
        private static bool s_Initialized;
        private readonly static ReplServiceRegistry s_ReplServiceRegistry = new ReplServiceRegistry();
        private readonly static HttpEnvelopeFactory s_EnvelopeFactory = new HttpEnvelopeFactory();
        private static ConsoleHttpServiceDependencies s_Dependencies;
        private static HealthEndpointHandler s_HealthEndpointHandler;
        private static CommandEndpointHandler s_CommandEndpointHandler;
        private static BatchEndpointHandler s_BatchEndpointHandler;
        private static DownloadEndpointHandler s_DownloadEndpointHandler;
#if UNITY_EDITOR
        private static CompletionEndpointHandler s_CompletionEndpointHandler;
#endif
        private static long s_MainThreadHeartbeatUtcTicks;
        private static volatile bool s_CachedIsUpdating;
        private static volatile bool s_CachedIsPlaying;
#if UNITY_EDITOR
        private static volatile int s_CachedScriptChangesWhilePlaying;
#endif

        public static int Port { get; private set; }

        private static void BootstrapDependencies()
        {
            s_Dependencies ??= new ConsoleHttpServiceDependencies(
                s_EnvelopeFactory,
                BuildHealthResponseSnapshot,
                WriteEnvelopeResponseAsync,
                sessionId => s_ReplServiceRegistry.BorrowEditorREPLCompiler(sessionId, s_EditorREPLCompilerGenerator),
                (sessionId, runtimeDllPath) => s_ReplServiceRegistry.BorrowRuntimeREPLCompiler(sessionId, runtimeDllPath, s_RuntimeREPLCompilerGenerator),
                s_ReplServiceRegistry.FindRuntimeCompileSet);
            s_HealthEndpointHandler ??= new HealthEndpointHandler(s_Dependencies);
            s_CommandEndpointHandler ??= new CommandEndpointHandler(s_Dependencies);
            s_BatchEndpointHandler ??= new BatchEndpointHandler(s_Dependencies);
            s_DownloadEndpointHandler ??= new DownloadEndpointHandler(s_Dependencies);
#if UNITY_EDITOR
            s_CompletionEndpointHandler ??= new CompletionEndpointHandler(s_Dependencies);
#endif
        }

        public static void InitializeForEditor(
            Func<IREPLCompiler> editorCompilerGenerator,
            Func<IREPLExecutor> editorExecutorGenerator,
            Func<string, IREPLCompiler> runtimeCompilerGenerator,
            Action onClearSessionCaches = null,
            Func<string, string, string, (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice)> statelessEditorCompiler = null,
            Func<string, string, string, string, (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice)> statelessRuntimeCompiler = null)
        {
#if UNITY_EDITOR
            MainThreadRequestRunner.InitializeEditor();
            RecordMainThreadHeartbeat();
            s_EditorREPLCompilerGenerator = editorCompilerGenerator ?? throw new ArgumentNullException(nameof(editorCompilerGenerator));
            s_EditorREPLExecutorGenerator = editorExecutorGenerator ?? throw new ArgumentNullException(nameof(editorExecutorGenerator));
            s_RuntimeREPLCompilerGenerator = runtimeCompilerGenerator ?? throw new ArgumentNullException(nameof(runtimeCompilerGenerator));
            s_OnClearSessionCaches = onClearSessionCaches;
            s_StatelessEditorCompiler = statelessEditorCompiler;
            s_StatelessRuntimeCompiler = statelessRuntimeCompiler;
            CompileSetStore.Initialize(Directory.GetParent(Application.dataPath).FullName);
            InitializeInternal();
#else
            throw new InvalidOperationException("InitializeForEditor can only be called in the Unity Editor.");
#endif
        }

        public static void InitializeForRuntime(Func<IREPLExecutor> runtimeExecutorGenerator)
        {
#if UNITY_EDITOR
            throw new InvalidOperationException("InitializeForRuntime can only be called in the Unity Runtime.");
#else
            MainThreadRequestRunner.InitializeRuntime();
            RecordMainThreadHeartbeat();
            EnsureRuntimeHealthHeartbeat();
            s_RuntimeREPLExecutorGenerator = runtimeExecutorGenerator ?? throw new ArgumentNullException(nameof(runtimeExecutorGenerator));
            InitializeInternal();
#endif
        }

        private static void InitializeInternal()
        {
            if (s_Initialized)
            {
                return;
            }

            var sw = Stopwatch.StartNew();

            BootstrapDependencies();
            StartListener();
            if (s_Listener?.IsListening != true)
            {
                // Listener failed — reset state so a future call can retry.
                s_Listener = null;
                Port = 0;
                ConsoleLog.Error("Service initialization failed: listener could not start");
                return;
            }

            s_Initialized = true;
#if UNITY_EDITOR
            var state = GetRefreshStateSnapshot();
            // Only a persisted Reloading phase is safely terminal here: reaching
            // initialization means that reload completed even when the
            // afterAssemblyReload event was missed. Requested/RefreshingAssets/
            // Compiling may still have play-mode-deferred compilation pending
            // (this method reruns on every play mode transition), so they keep
            // their OnEditorUpdate exits instead of being forced ready.
            if (state.PhaseValue == RefreshPhase.Reloading)
            {
                state.reloadObserved = true;
                SetPhase(state, RefreshPhase.Ready);
                state.message = "Service recovered after refresh";
            }
            // Always persist so that direct-launch discovery can read the port
            // even before any refresh cycle has run.
            SaveRefreshState(state);
#endif

            sw.Stop();
            ConsoleLog.Info($"Initialized service on port {Port}, elapsed={sw.ElapsedMilliseconds}ms");
        }

        public static void Shutdown()
        {
            if (!s_Initialized)
            {
                return;
            }

            s_Initialized = false;

            ClearSessionState();

            s_Listener?.Stop();
            s_Listener = null;
            Port = 0;

            ConsoleLog.Info("Service shutdown");
        }

        private static void StartListener()
        {
#if UNITY_EDITOR
            var defaultPort = EDITOR_PORT;
#else
            var defaultPort = PLAYER_PORT;
#endif
            if (TryStartHttpListener(defaultPort, 50000))
            {
                ThreadPool.QueueUserWorkItem(_ => _ = ListenForRequests());
            }
        }

        private static bool TryStartHttpListener(int minPort, int maxPort)
        {
            var currentTry = 0;
            const int maxTry = 10;

            Port = minPort;
            while (Port < maxPort)
            {
                try
                {
                    s_Listener = new HttpListener();
                    s_Listener.Prefixes.Add($"http://*:{Port}/CSharpConsole/");
                    s_Listener.Start();

                    ConsoleLog.Info($"HttpListener started on port {Port}");

                    return true;
                }
                catch (Exception ex) when (ex is HttpListenerException || ex is SocketException)
                {
                    s_Listener?.Close();
                    s_Listener = null;
                    Port++;
                    currentTry++;
                    if (currentTry > maxTry)
                    {
                        ConsoleLog.Error($"Failed to start HttpListener after {maxTry} attempts (ports {minPort}-{Port - 1}). {ex}");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    ConsoleLog.Error($"Failed to start HttpListener: {ex} {ex.Message}");
                    return false;
                }
            }

            return false;
        }

        private static async Task ListenForRequests()
        {
            var listener = s_Listener;
            if (listener == null)
            {
                return;
            }

            while (listener.IsListening)
            {
                HttpListenerContext context;

                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception e)
                {
                    ConsoleLog.Warning($"Listener exception: {e}");
                    continue;
                }

                var rawContentType = context.Request.ContentType;
                var contentType = rawContentType?.Split(';')[0].Trim().ToLowerInvariant();
                var path = context.Request.Url.AbsolutePath.ToLowerInvariant();

                // Every route takes a POST body except the download, which is a
                // plain GET so that Range requests work as they normally would.
                var isDownloadGet = context.Request.HttpMethod == "GET" && path.EndsWith("/download");
                if (context.Request.HttpMethod != "POST" && !isDownloadGet)
                {
                    context.Response.StatusCode = 405;
                    context.Response.Close();
                    continue;
                }

                try
                {
                    await DispatchRequestByContentType(context, contentType, path);
                }
                catch (Exception dispatchEx)
                {
                    ConsoleLog.Error($"Dispatch failed on path={path} contentType={contentType}: {dispatchEx}");
                    try
                    {
                        context.Response.StatusCode = 500;
                        context.Response.Close();
                    }
                    catch
                    {
                        // Client may have already disconnected; nothing more we can do.
                    }
                }
            }
        }

        private static async Task DispatchRequestByContentType(HttpListenerContext context, string contentType, string path)
        {
            // A download is a GET with no body, so it carries no content type
            // and has to be routed ahead of the content-type switch.
            if (path.EndsWith("/download"))
            {
                await s_DownloadEndpointHandler.Handle(context);
                return;
            }

            switch (contentType)
            {
                case "application/json":
                    if (await TryDispatchJsonRoute(context, path))
                    {
                        return;
                    }

                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    break;
                case "application/octet-stream":
                    if (await TryDispatchBinaryRoute(context, path))
                    {
                        return;
                    }

                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    break;
                default:
                    ConsoleLog.Warning($"Unsupported content-type: {contentType}");
                    context.Response.StatusCode = 415;
                    context.Response.Close();
                    break;
            }
        }

        private static async Task<bool> TryDispatchJsonRoute(HttpListenerContext context, string path)
        {
            // /health/probe is a read-only version preflight route distinct from /health so
            // 2.5 services (whose /health evicts idle sessions) return 404 without side effects.
            // /health remains available for cross-version diagnostics and port discovery.
#if UNITY_EDITOR
            if (path.EndsWith("/editor"))
            {
                await ProcessEditorREPL(context);
                return true;
            }

            if (path.EndsWith("/compile"))
            {
                await ProcessCompileRuntimeREPL(context);
                return true;
            }

            if (path.EndsWith("/completion"))
            {
                await s_CompletionEndpointHandler.Handle(context);
                return true;
            }

            if (path.EndsWith("/editor-compile"))
            {
                await ProcessEditorCompileOnly(context);
                return true;
            }

            if (path.EndsWith("/runtime-compile"))
            {
                await ProcessRuntimeCompileOnly(context);
                return true;
            }

            if (path.EndsWith("/refresh"))
            {
                await ProcessRefresh(context);
                return true;
            }

#endif
            if (path.EndsWith("/command"))
            {
                await s_CommandEndpointHandler.Handle(context);
                return true;
            }
            if (path.EndsWith("/batch"))
            {
                await s_BatchEndpointHandler.Handle(context);
                return true;
            }
            if (path.EndsWith("/health") || path.EndsWith("/health/probe"))
            {
                await s_HealthEndpointHandler.Handle(context);
                return true;
            }

            if (path.EndsWith("/execute"))
            {
                await ProcessExecuteRuntimeREPL(context);
                return true;
            }

            return false;
        }

        private static Task<bool> TryDispatchBinaryRoute(HttpListenerContext context, string path)
        {
#if UNITY_EDITOR
            if (path.EndsWith("/upload-dlls"))
            {
                return ReturnTrueAfter(ProcessUploadDlls(context));
            }

            if (path.EndsWith("/compile-set"))
            {
                return ReturnTrueAfter(ProcessCompileSet(context));
            }
#endif
            return Task.FromResult(false);
        }

#if UNITY_EDITOR
        private static async Task<bool> ReturnTrueAfter(Task handler)
        {
            await handler;
            return true;
        }
#endif

        internal static List<SessionStateInfo> ListSessions()
        {
            return s_ReplServiceRegistry.ListSessions();
        }

        internal static bool HasCompilerForSession(string sessionId)
        {
            return s_ReplServiceRegistry.HasCompilerForSession(sessionId);
        }

        internal static bool HasExecutorForSession(string sessionId)
        {
            return s_ReplServiceRegistry.HasExecutorForSession(sessionId);
        }

        internal static bool ResetSessionState(string sessionId)
        {
            return s_ReplServiceRegistry.ResetSessionState(sessionId);
        }

        private static void ClearSessionState()
        {
            s_ReplServiceRegistry.ClearAll();
            s_OnClearSessionCaches?.Invoke();
        }

#if UNITY_EDITOR
        private static (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice) CompileEditorStateless(string code, string defines, string defaultUsing)
        {
            if (s_StatelessEditorCompiler != null)
            {
                return s_StatelessEditorCompiler(code, defines, defaultUsing);
            }

            var transientCompiler = s_EditorREPLCompilerGenerator();
            try
            {
                var (bytes, cls, err) = transientCompiler.Compile(code, defines, defaultUsing);
                var notice = ConsumeCompilerNotice(transientCompiler);
                return (bytes, cls, err, notice);
            }
            finally
            {
                (transientCompiler as IDisposable)?.Dispose();
            }
        }

        private static (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice) CompileRuntimeStateless(string runtimeDllPath, string code, string defines, string defaultUsing)
        {
            if (s_StatelessRuntimeCompiler != null)
            {
                return s_StatelessRuntimeCompiler(runtimeDllPath, code, defines, defaultUsing);
            }

            var transientCompiler = s_RuntimeREPLCompilerGenerator(runtimeDllPath);
            try
            {
                var (bytes, cls, err) = transientCompiler.Compile(code, defines, defaultUsing);
                var notice = ConsumeCompilerNotice(transientCompiler);
                return (bytes, cls, err, notice);
            }
            finally
            {
                (transientCompiler as IDisposable)?.Dispose();
            }
        }

        private static string ConsumeCompilerNotice(IREPLCompiler compiler)
        {
            return (compiler as IREPLCompilerNoticeProvider)?.ConsumeNotice() ?? "";
        }

        private static string CombineCompilerNotice(string notice, string result)
        {
            if (string.IsNullOrEmpty(notice))
            {
                return result ?? "";
            }

            if (string.IsNullOrEmpty(result))
            {
                return notice;
            }

            return $"{notice}\n\n{result}";
        }

        private static async Task ProcessEditorREPL(HttpListenerContext context)
        {
            var message = await ConsoleHttpServiceDependencies.ReadRequestBodyAsync(context);
            HttpResponseEnvelope response;
            string uuid = null;
            try
            {
                var req = JsonUtility.FromJson<EditorREPLRequest>(message);
                if (await RejectVersionMismatch(context, req?.packageVersion, req?.uuid))
                {
                    return;
                }

                var code = req.content;
                var defines = req.defines;
                var defaultUsing = req.defaultUsing;
                uuid = req.uuid;
                var reset = req.reset;
                var isEphemeral = req.ephemeral && !reset;
                ConsoleLog.Debug($"Editor request: codeLength={code.Length}, session={uuid}, reset={reset}, ephemeral={isEphemeral}");

                var result = await MainThreadRequestRunner.RunOnMainThreadAsync(async () =>
                {
                    if (reset)
                    {
                        s_ReplServiceRegistry.ResetSessionState(uuid);
                        return "REPL reset";
                    }

                    if (isEphemeral)
                    {
                        var (ephemeralBytes, ephemeralClass, ephemeralError, ephemeralNotice) =
                            CompileEditorStateless(code, defines, defaultUsing);
                        if (!string.IsNullOrEmpty(ephemeralError))
                        {
                            return $"Compile failed:\n{ephemeralError}";
                        }

                        if (ephemeralBytes == null)
                        {
                            return ephemeralNotice ?? "";
                        }

                        var ephemeralResult = await Executor.REPLExecutor.ExecuteEphemeralAsync(ephemeralBytes, ephemeralClass);
                        return CombineCompilerNotice(ephemeralNotice, ephemeralResult?.ToString());
                    }

                    using var compilerLease = s_ReplServiceRegistry.BorrowEditorREPLCompiler(uuid, s_EditorREPLCompilerGenerator);
                    var compiler = compilerLease.Compiler;
                    var (assemblyBytes, scriptClassName, errorMsg) = compiler.Compile(code, defines, defaultUsing);
                    var compilerNotice = ConsumeCompilerNotice(compiler);

                    if (!string.IsNullOrEmpty(errorMsg))
                    {
                        return $"Compile failed:\n{errorMsg}";
                    }

                    if (assemblyBytes == null)
                    {
                        return compilerNotice;
                    }

                    var executor = s_ReplServiceRegistry.FetchExecutor(uuid, s_EditorREPLExecutorGenerator);
                    var evalResult = await executor.ExecuteAsync(assemblyBytes, scriptClassName);
                    return CombineCompilerNotice(compilerNotice, evalResult?.ToString());
                });

                response = s_EnvelopeFactory.CreateTextEnvelope("execute", result, uuid);
            }
            catch (Exception e)
            {
                response = s_EnvelopeFactory.CreateTextEnvelope("execute", $"C# Exception: {e}", uuid);
            }

            await WriteEnvelopeResponseAsync(context, response, "Editor");
        }

        private static async Task ProcessEditorCompileOnly(HttpListenerContext context)
        {
            var message = await ConsoleHttpServiceDependencies.ReadRequestBodyAsync(context);
            var req = JsonUtility.FromJson<EditorREPLRequest>(message);
            if (await RejectVersionMismatch(context, req?.packageVersion, req?.uuid))
            {
                return;
            }

            if (req.ephemeral && !req.reset)
            {
                await CompileStatelessAndRespond(
                    context,
                    () => CompileEditorStateless(req.content, req.defines, req.defaultUsing),
                    "EditorCompile");
                return;
            }

            using var compilerLease = s_ReplServiceRegistry.BorrowEditorREPLCompiler(req.uuid, s_EditorREPLCompilerGenerator);
            await CompileAndRespond(context, compilerLease.Compiler, req.content, req.defines, req.defaultUsing, "EditorCompile");
        }

        private static async Task ProcessRuntimeCompileOnly(HttpListenerContext context)
        {
            var message = await ConsoleHttpServiceDependencies.ReadRequestBodyAsync(context);
            var req = JsonUtility.FromJson<CompileREPLRequest>(message);
            if (await RejectVersionMismatch(context, req?.packageVersion, req?.uuid))
            {
                return;
            }

            if (!string.IsNullOrEmpty(req.targetIP))
            {
                var (_, failure) = await FetchPlayerBuildGuid(req.targetIP, req.targetPort);
                if (failure != null)
                {
                    await WriteEnvelopeResponseAsync(context, Refuse(failure, req.uuid), "RuntimeCompile");
                    return;
                }
            }

            if (req.ephemeral && !req.reset)
            {
                await CompileStatelessAndRespond(
                    context,
                    () => CompileRuntimeStateless(req.runtimeDllPath, req.content, req.defines, req.defaultUsing),
                    "RuntimeCompile");
                return;
            }

            using var compilerLease = s_ReplServiceRegistry.BorrowRuntimeREPLCompiler(req.uuid, req.runtimeDllPath, s_RuntimeREPLCompilerGenerator);
            await CompileAndRespond(context, compilerLease.Compiler, req.content, req.defines, req.defaultUsing, "RuntimeCompile");
        }

        private static async Task CompileStatelessAndRespond(
            HttpListenerContext context,
            Func<(byte[] assemblyBytes, string scriptClass, string errorMsg, string notice)> compileAction,
            string endpointName)
        {
            CompileOnlyResponse responseData;
            var compilerNotice = "";
            try
            {
                var (assemblyBytes, scriptClassName, errorMsg, notice) = compileAction();
                compilerNotice = notice ?? "";
                responseData = new CompileOnlyResponse
                {
                    dllBase64 = assemblyBytes != null ? Convert.ToBase64String(assemblyBytes) : "",
                    className = scriptClassName ?? "",
                    error = errorMsg ?? ""
                };
            }
            catch (Exception e)
            {
                responseData = new CompileOnlyResponse { error = e.ToString() };
            }

            var ok = string.IsNullOrEmpty(responseData.error);
            var summary = ok
                ? (string.IsNullOrEmpty(compilerNotice) ? "Compile succeeded" : compilerNotice)
                : responseData.error;
            var envelope = s_EnvelopeFactory.CreateEnvelope(ok, "compile", ok ? "ok" : "compile_error", summary, "", JsonUtility.ToJson(responseData));
            await WriteEnvelopeResponseAsync(context, envelope, endpointName);
        }

        private static async Task CompileAndRespond(
            HttpListenerContext context,
            IREPLCompiler compiler,
            string code,
            string defines,
            string defaultUsing,
            string endpointName = "EditorCompile")
        {
            CompileOnlyResponse responseData;
            var compilerNotice = "";
            try
            {
                var (assemblyBytes, scriptClassName, errorMsg) = compiler.Compile(code, defines, defaultUsing);
                compilerNotice = ConsumeCompilerNotice(compiler);
                responseData = new CompileOnlyResponse
                {
                    dllBase64 = assemblyBytes != null ? Convert.ToBase64String(assemblyBytes) : "",
                    className = scriptClassName ?? "",
                    error = errorMsg ?? ""
                };
            }
            catch (Exception e)
            {
                responseData = new CompileOnlyResponse { error = e.ToString() };
            }

            var ok = string.IsNullOrEmpty(responseData.error);
            var summary = ok
                ? (string.IsNullOrEmpty(compilerNotice) ? "Compile succeeded" : compilerNotice)
                : responseData.error;
            var envelope = s_EnvelopeFactory.CreateEnvelope(ok, "compile", ok ? "ok" : "compile_error", summary, "", JsonUtility.ToJson(responseData));
            await WriteEnvelopeResponseAsync(context, envelope, endpointName);
        }
#endif

        internal static HealthResponse BuildHealthResponseSnapshot()
        {
            // Version probes must be read-only. The heartbeat handles idle eviction.
            var state = GetRefreshStateSnapshot();
            return new HealthResponse
            {
                ok = true,
                initialized = s_Initialized,
#if UNITY_EDITOR
                isEditor = true,
                isCompiling = s_CachedIsCompiling,
                compileFailed = s_CachedCompileFailed,
                scriptChangesWhilePlaying = DescribeScriptChangesWhilePlaying(s_CachedScriptChangesWhilePlaying),
                buildGuid = "",
#else
                isEditor = false,
                isCompiling = false,
                compileFailed = false,
                scriptChangesWhilePlaying = "",
                buildGuid = ConsoleBuildIdentity.BuildGuid,
#endif
                isUpdating = s_CachedIsUpdating,
                isPlaying = s_CachedIsPlaying,
                mainThreadHeartbeatAgeMs = GetMainThreadHeartbeatAgeMs(),
                port = Port,
                refreshing = IsActiveRefreshPhase(state.PhaseValue),
                generation = Mathf.Max(0, state.generation),
                editorState = GetEditorState(state),
                packageVersion = ConsoleServiceConfig.PackageVersion,
                protocolVersion = ConsoleServiceConfig.ProtocolVersion,
                unityVersion = Application.unityVersion,
                operation = state
            };
        }

        private static async Task WriteJsonResponseAsync(HttpListenerContext context, string responseJson)
        {
            try
            {
                context.Response.ContentType = "application/json";
                var buffer = Encoding.UTF8.GetBytes(responseJson);
                await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            }
            finally
            {
                context.Response.OutputStream.Close();
            }
        }

        // Closing a response while the request body sits unread makes Windows
        // tear the connection down with RST instead of FIN, and the client sees
        // a dropped call rather than the answer that was written for it. Every
        // route that reads its body is unaffected; /health never needed one, and
        // it failed 8 times in 40 calls against a player until this was added.
        private static async Task DrainRequestBodyAsync(HttpListenerContext context)
        {
            try
            {
                if (!context.Request.HasEntityBody)
                {
                    return;
                }

                using (var body = context.Request.InputStream)
                {
                    await body.CopyToAsync(Stream.Null);
                }
            }
            catch (Exception)
            {
                // The body is not wanted, only consumed; a client that hung up
                // mid-send has nothing left worth reporting.
            }
        }

        private static async Task WriteEnvelopeResponseAsync(HttpListenerContext context, HttpResponseEnvelope response, string endpoint)
        {
            try
            {
                await DrainRequestBodyAsync(context);
                await WriteJsonResponseAsync(context, JsonUtility.ToJson(response));
            }
            catch (ObjectDisposedException)
            {
                ConsoleLog.Warning($"[{endpoint}] Response write skipped (client already disconnected)");
            }
            catch (IOException e)
            {
                ConsoleLog.Warning($"[{endpoint}] Response write failed (client disconnected): {e.Message}");
            }
            catch (Exception e)
            {
                ConsoleLog.Error($"[{endpoint}] Response write exception: {e}");
            }
        }

        private static void RecordMainThreadHeartbeat()
        {
            Interlocked.Exchange(ref s_MainThreadHeartbeatUtcTicks, DateTime.UtcNow.Ticks);
#if UNITY_EDITOR
            s_CachedIsUpdating = EditorApplication.isUpdating;
            s_CachedIsPlaying = EditorApplication.isPlaying;
            s_CachedScriptChangesWhilePlaying = EditorPrefs.GetInt(SCRIPT_CHANGES_WHILE_PLAYING_PREF_KEY, 0);
#else
            s_CachedIsUpdating = false;
            s_CachedIsPlaying = Application.isPlaying;
#endif
        }

        private static int GetMainThreadHeartbeatAgeMs()
        {
            var lastTicks = Interlocked.Read(ref s_MainThreadHeartbeatUtcTicks);
            if (lastTicks <= 0)
            {
                return -1;
            }

            var elapsedTicks = Math.Max(0, DateTime.UtcNow.Ticks - lastTicks);
            var elapsedMs = elapsedTicks / TimeSpan.TicksPerMillisecond;
            return elapsedMs > int.MaxValue ? int.MaxValue : (int)elapsedMs;
        }

#if !UNITY_EDITOR
        private sealed class RuntimeHealthHeartbeat : MonoBehaviour
        {
            private void Update()
            {
                RecordMainThreadHeartbeat();
                s_ReplServiceRegistry.EvictIdleSessionsIfDue();
            }
        }

        private static RuntimeHealthHeartbeat s_RuntimeHealthHeartbeat;

        /// <summary>
        /// Runs before the s_Initialized guard, so a second ConsoleInitialize call
        /// reaches it too; the field keeps that call from adding a second object.
        /// </summary>
        private static void EnsureRuntimeHealthHeartbeat()
        {
            if (s_RuntimeHealthHeartbeat != null)
            {
                return;
            }

            var heartbeatObject = new GameObject("CSharpConsoleHealthHeartbeat")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            UnityEngine.Object.DontDestroyOnLoad(heartbeatObject);
            s_RuntimeHealthHeartbeat = heartbeatObject.AddComponent<RuntimeHealthHeartbeat>();
        }
#endif

#if UNITY_EDITOR
        private const string REFRESH_ACTION = "refresh_and_compile";
        private const double REFRESH_GRACE_SECONDS = 2.0;
        private const double REFRESH_TRIGGER_TIMEOUT_SECONDS = 10.0;
        private const int COMPILING_QUIET_UPDATES = 3;
        // EditorPrefs key backing Preferences > General > Script Changes While Playing
        // (UnityEditor.ScriptChangesDuringPlayOptions).
        private const string SCRIPT_CHANGES_WHILE_PLAYING_PREF_KEY = "ScriptCompilationDuringPlay";
        private static RefreshOperationState s_CachedRefreshState;
        private static long s_RefreshRequestedAtTicks;
        private static double s_RefreshTriggeredAtEditorTime;
        private static double s_CompilingQuietSinceEditorTime;
        private static int s_CompilingQuietUpdates;
        private static string[] s_PendingChangedFiles;

        // Cached on the main thread so /health (background HTTP thread) can read
        // them safely. UnityEditor.EditorUtility.scriptCompilationFailed throws
        // UnityException when accessed off-main-thread on Unity 2022.
        private static volatile bool s_CachedIsCompiling;
        private static volatile bool s_CachedCompileFailed;

        private static void RefreshCompilationFlagCache()
        {
            RecordMainThreadHeartbeat();
            s_CachedIsCompiling = EditorApplication.isCompiling;
            s_CachedCompileFailed = EditorUtility.scriptCompilationFailed;
        }

        private static string DescribeScriptChangesWhilePlaying(int value)
        {
            return value switch
            {
                0 => "recompile_and_continue",
                1 => "recompile_after_finished",
                2 => "stop_and_recompile",
                _ => ""
            };
        }

        private static string GetRefreshStatePath()
        {
            return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Temp", "CSharpConsole", "refresh_state.json"));
        }

        private static RefreshOperationState LoadRefreshState()
        {
            try
            {
                var path = GetRefreshStatePath();
                if (!File.Exists(path))
                {
                    return null;
                }

                var json = File.ReadAllText(path);
                return string.IsNullOrWhiteSpace(json)
                    ? null
                    : NormalizeRefreshState(JsonUtility.FromJson<RefreshOperationState>(json));
            }
            catch (Exception e)
            {
                ConsoleLog.Debug($"Failed to read refresh state: {e}");
                return null;
            }
        }

        private static RefreshOperationState GetRefreshStateSnapshot()
        {
            if (s_CachedRefreshState != null)
            {
                return NormalizeRefreshState(s_CachedRefreshState);
            }

            return NormalizeRefreshState(LoadRefreshState() ?? new RefreshOperationState());
        }

        private static void SaveRefreshState(RefreshOperationState state)
        {
            try
            {
                state = NormalizeRefreshState(state);
                s_CachedRefreshState = state;
                var path = GetRefreshStatePath();
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(path, JsonUtility.ToJson(state));
            }
            catch (Exception e)
            {
                ConsoleLog.Warning($"Failed to write refresh state: {e}");
            }
        }

        private static RefreshOperationState NormalizeRefreshState(RefreshOperationState state)
        {
            state ??= new RefreshOperationState();
            state.SyncPhaseFromSerialized();
            state.effectivePort = Port;
            return state;
        }

        private static void SetPhase(RefreshOperationState state, RefreshPhase phase)
        {
            state.PhaseValue = phase;
        }

        private static bool IsActiveRefreshPhase(RefreshPhase phase)
        {
            return phase == RefreshPhase.Requested
                || phase == RefreshPhase.RefreshingAssets
                || phase == RefreshPhase.Compiling
                || phase == RefreshPhase.Reloading;
        }

        private static void UpdateRefreshState(Action<RefreshOperationState> update)
        {
            var state = GetRefreshStateSnapshot();
            update(state);
            SaveRefreshState(state);
        }

        private static int GetCurrentGeneration()
        {
            return Mathf.Max(0, GetRefreshStateSnapshot().generation);
        }

        private static void MarkRefreshFailed(string message)
        {
            UpdateRefreshState(state =>
            {
                SetPhase(state, RefreshPhase.Failed);
                state.message = message ?? "Refresh failed";
            });
        }

        private static void MarkRefreshReady(string message = null)
        {
            UpdateRefreshState(state =>
            {
                SetPhase(state, RefreshPhase.Ready);
                state.message = string.IsNullOrEmpty(message) ? "Refresh completed" : message;
            });
        }

        private static string GetEditorState(RefreshOperationState state)
        {
            if (!s_Initialized)
            {
                return "stopped";
            }

            state = NormalizeRefreshState(state);
            if (state.PhaseValue == RefreshPhase.None)
            {
                return PhaseToString(RefreshPhase.Ready);
            }

            if (state.PhaseValue == RefreshPhase.Failed)
            {
                return PhaseToString(RefreshPhase.Failed);
            }

            if (IsActiveRefreshPhase(state.PhaseValue))
            {
                return PhaseToString(state.PhaseValue);
            }

            return PhaseToString(RefreshPhase.Ready);
        }
#else
        private static RefreshOperationState GetRefreshStateSnapshot()
        {
            return new RefreshOperationState();
        }

        private static bool IsActiveRefreshPhase(RefreshPhase phase)
        {
            return false;
        }

        private static string GetEditorState(RefreshOperationState state)
        {
            return s_Initialized ? PhaseToString(RefreshPhase.Ready) : "stopped";
        }
#endif

#if UNITY_EDITOR
        public static void RegisterRefreshLifecycleCallbacks()
        {
            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished -= OnCompilationFinished;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload -= OnAfterAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterAssemblyReload;
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
            RefreshCompilationFlagCache();
        }

        private static async Task ProcessRefresh(HttpListenerContext context)
        {
            RefreshResponse responseData;
            try
            {
                var body = await ConsoleHttpServiceDependencies.ReadRequestBodyAsync(context);
                var request = !string.IsNullOrWhiteSpace(body)
                    ? JsonUtility.FromJson<RefreshRequest>(body)
                    : null;

                if (await RejectVersionMismatch(context, request?.packageVersion, ""))
                {
                    return;
                }

                var exitPlayModeRequested = false;
                if (request != null && request.exitPlayModeIfNeeded)
                {
                    MainThreadRequestRunner.Post(() =>
                    {
                        if (EditorApplication.isPlaying)
                        {
                            EditorApplication.isPlaying = false;
                        }
                    });
                    exitPlayModeRequested = true;
                }

                var current = GetRefreshStateSnapshot();
                if (IsActiveRefreshPhase(current.PhaseValue))
                {
                    responseData = new RefreshResponse
                    {
                        ok = true,
                        accepted = false,
                        sessionsCleared = false,
                        refreshing = true,
                        exitPlayModeRequested = exitPlayModeRequested,
                        generation = current.generation,
                        message = "Refresh already in progress",
                        operation = current
                    };
                }
                else
                {
                    var nextGeneration = Mathf.Max(0, current.generation) + 1;
                    var requestedAtUtc = DateTime.UtcNow.ToString("O");
                    var opId = Guid.NewGuid().ToString("N");
                    var nextState = new RefreshOperationState
                    {
                        opId = opId,
                        requestedAtUtc = requestedAtUtc,
                        action = REFRESH_ACTION,
                        compileRequested = true,
                        reloadObserved = false,
                        generation = nextGeneration,
                        message = "Refresh requested",
                        PhaseValue = RefreshPhase.Requested
                    };
                    SaveRefreshState(nextState);

                    ClearSessionState();

                    // Record request time (thread-safe) so OnEditorUpdate doesn't
                    // use a stale s_RefreshTriggeredAtEditorTime from a previous refresh.
                    s_RefreshRequestedAtTicks = DateTimeOffset.UtcNow.Ticks;

                    // Pass explicit file list to TriggerRefresh (if provided).
                    s_PendingChangedFiles = request?.changedFiles;

                    responseData = new RefreshResponse
                    {
                        ok = true,
                        accepted = true,
                        sessionsCleared = true,
                        refreshing = true,
                        exitPlayModeRequested = exitPlayModeRequested,
                        generation = nextState.generation,
                        message = "Refresh and script compilation scheduled. Existing compiler/executor sessions were cleared.",
                        operation = nextState
                    };

                    // Schedule on main thread via the thread-safe dispatcher.
                    // EditorApplication.delayCall is not reliable from HTTP threads.
                    MainThreadRequestRunner.Post(TriggerRefresh);
                }
            }
            catch (Exception e)
            {
                MarkRefreshFailed(e.ToString());
                responseData = new RefreshResponse
                {
                    ok = false,
                    accepted = false,
                    sessionsCleared = false,
                    refreshing = false,
                    generation = GetCurrentGeneration(),
                    message = e.ToString(),
                    operation = GetRefreshStateSnapshot()
                };
            }

            var ok = responseData.ok;
            var resultType = ok ? "ok" : "system_error";
            var summary = responseData.message ?? (ok ? "Refresh accepted" : "Refresh failed");
            var envelope = s_EnvelopeFactory.CreateEnvelope(ok, "bootstrap", resultType, summary, "", JsonUtility.ToJson(responseData));
            await WriteEnvelopeResponseAsync(context, envelope, "Refresh");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(System.IntPtr hWnd);

        /// <summary>
        /// Bring the Unity Editor window to the foreground so the OS file watcher
        /// queue is flushed.  This makes AssetDatabase.Refresh() reliable even
        /// when Unity was running in the background.
        /// </summary>
        private static void ActivateEditorWindow()
        {
            try
            {
                var hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                if (hwnd != System.IntPtr.Zero)
                    SetForegroundWindow(hwnd);
            }
            catch { /* best-effort, non-Windows platforms ignore this */ }
        }

        private static void TriggerRefresh()
        {
            try
            {
                s_RefreshTriggeredAtEditorTime = EditorApplication.timeSinceStartup;

                // Consume the pending file list (set by ProcessRefresh on the HTTP thread).
                var explicitFiles = s_PendingChangedFiles;
                s_PendingChangedFiles = null;

                if (explicitFiles != null && explicitFiles.Length > 0)
                    TriggerRefreshTargeted(explicitFiles);
                else
                    TriggerRefreshFull();
            }
            catch (Exception e)
            {
                MarkRefreshFailed(e.ToString());
                ConsoleLog.Warning($"Refresh failed: {e}");
            }
        }

        /// <summary>
        /// Targeted refresh: caller provides exact file paths.
        /// Fast — no directory scanning, works for any path (Assets/, Packages/, etc.).
        /// </summary>
        private static void TriggerRefreshTargeted(string[] files)
        {
            UpdateRefreshState(state =>
            {
                SetPhase(state, RefreshPhase.RefreshingAssets);
                state.message = $"Importing {files.Length} file(s)";
            });

            var scriptCount = 0;
            var otherCount = 0;
            try
            {
                AssetDatabase.StartAssetEditing();
                foreach (var path in files)
                {
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        scriptCount++;
                    else
                        otherCount++;
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            if (scriptCount > 0)
                CompilationPipeline.RequestScriptCompilation();

            UpdateRefreshState(state =>
            {
                state.compileRequested = scriptCount > 0;
                if (EditorApplication.isCompiling)
                {
                    SetPhase(state, RefreshPhase.Compiling);
                    state.message = $"Compiling ({scriptCount} script(s), {otherCount} asset(s) updated)";
                }
                else
                {
                    SetPhase(state, RefreshPhase.RefreshingAssets);
                    state.message = scriptCount > 0
                        ? $"Waiting for compilation ({scriptCount} script(s), {otherCount} asset(s) updated)"
                        : $"{otherCount} non-script asset(s) refreshed";
                }
            });
        }

        /// <summary>
        /// Full refresh: no file list provided.
        /// Activates the editor window to flush file-watcher events, then
        /// lets AssetDatabase.Refresh() handle everything — detection, import,
        /// compilation, and domain reload are all managed by Unity.
        /// </summary>
        private static void TriggerRefreshFull()
        {
            UpdateRefreshState(state =>
            {
                SetPhase(state, RefreshPhase.RefreshingAssets);
                state.message = "Activating editor and refreshing assets";
            });

            // Bring editor to foreground so the OS file-watcher queue is flushed.
            // Without this, Refresh() misses external changes when Unity is in the background.
            ActivateEditorWindow();

            // Unity handles everything: detect changes, import, trigger compilation.
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            UpdateRefreshState(state =>
            {
                state.compileRequested = EditorApplication.isCompiling;
                if (EditorApplication.isCompiling)
                {
                    SetPhase(state, RefreshPhase.Compiling);
                    state.message = "Compiling after full asset refresh";
                }
                else
                {
                    SetPhase(state, RefreshPhase.RefreshingAssets);
                    state.message = "Asset refresh completed";
                }
            });
        }

        // Full-refresh mode uses ActivateEditorWindow() + AssetDatabase.Refresh(),
        // letting Unity handle detection, import, and compilation natively.
        // Targeted mode (changedFiles) uses ImportAsset directly in TriggerRefreshTargeted.

        private static void OnCompilationStarted(object _)
        {
            UpdateRefreshState(state =>
            {
                if (IsActiveRefreshPhase(state.PhaseValue))
                {
                    SetPhase(state, RefreshPhase.Compiling);
                    state.message = "Script compilation started";
                }
            });
        }

        private static void OnCompilationFinished(object _)
        {
            UpdateRefreshState(state =>
            {
                if (state.PhaseValue == RefreshPhase.Compiling)
                {
                    state.message = "Script compilation finished, waiting for reload or idle";
                }
            });
        }

        private static void OnBeforeAssemblyReload()
        {
            // Stop listener before domain unload to prevent port leak and drift.
            Shutdown();

            UpdateRefreshState(state =>
            {
                if (IsActiveRefreshPhase(state.PhaseValue) || state.PhaseValue == RefreshPhase.Ready)
                {
                    SetPhase(state, RefreshPhase.Reloading);
                    state.message = "Assembly reload started";
                }
            });
        }

        private static void OnAfterAssemblyReload()
        {
            UpdateRefreshState(state =>
            {
                state.reloadObserved = true;
                SetPhase(state, RefreshPhase.Ready);
                state.message = "Assembly reload finished";
            });
        }

        private static void OnEditorUpdate()
        {
            RefreshCompilationFlagCache();
            s_ReplServiceRegistry.EvictIdleSessionsIfDue();

            var state = GetRefreshStateSnapshot();
            if (!IsActiveRefreshPhase(state.PhaseValue))
            {
                return;
            }

            if (EditorApplication.isCompiling)
            {
                s_CompilingQuietUpdates = 0;
                if (state.PhaseValue != RefreshPhase.Compiling)
                {
                    UpdateRefreshState(s =>
                    {
                        SetPhase(s, RefreshPhase.Compiling);
                        s.message = "Script compilation in progress";
                    });
                }
                return;
            }

            if (EditorApplication.isUpdating)
            {
                s_CompilingQuietUpdates = 0;
                return;
            }

            // Play mode defers requested script compilation (per the Script
            // Changes While Playing preference), so the two timeout exits below
            // would report ready while a compile is still pending. Slide their
            // baselines until the editor is back in edit mode; that also restarts
            // the timers cleanly at the moment the deferral lifts.
            if (state.compileRequested
                && EditorApplication.isPlayingOrWillChangePlaymode
                && (state.PhaseValue == RefreshPhase.Requested || state.PhaseValue == RefreshPhase.RefreshingAssets))
            {
                s_RefreshRequestedAtTicks = DateTimeOffset.UtcNow.Ticks;
                s_RefreshTriggeredAtEditorTime = EditorApplication.timeSinceStartup;
                const string deferringMessage = "Play mode is deferring script compilation; waiting for edit mode";
                if (!string.Equals(state.message, deferringMessage, StringComparison.Ordinal))
                {
                    UpdateRefreshState(s => s.message = deferringMessage);
                }
                return;
            }

            // Requested phase: TriggerRefresh hasn't run yet (scheduled via delayCall).
            // Wait for it — only apply a safety timeout to prevent infinite hang.
            if (state.PhaseValue == RefreshPhase.Requested)
            {
                var elapsedSec = (DateTimeOffset.UtcNow.Ticks - s_RefreshRequestedAtTicks) / (double)TimeSpan.TicksPerSecond;
                if (elapsedSec < REFRESH_TRIGGER_TIMEOUT_SECONDS)
                    return;
                MarkRefreshReady("Refresh trigger timed out");
                return;
            }

            if (state.PhaseValue == RefreshPhase.RefreshingAssets)
            {
                // No script changes — no compilation expected, done immediately.
                if (!state.compileRequested)
                {
                    MarkRefreshReady("Asset refresh completed without script compilation");
                    return;
                }

                // Scripts were imported and compilation was requested.
                // With ForceSynchronousImport, isCompiling usually becomes true
                // immediately; this grace period is a safety net.
                if (EditorApplication.timeSinceStartup - s_RefreshTriggeredAtEditorTime < REFRESH_GRACE_SECONDS)
                    return;

                MarkRefreshReady("Refresh completed without observable compilation work");
                return;
            }

            // Compiling exits on the observed level, not on the edge event:
            // OnCompilationFinished can fire while the editor still reports busy,
            // and its one-shot continuation would then be lost. Require a short
            // quiet window so a ready blip cannot precede an imminent assembly
            // reload.
            if (state.PhaseValue == RefreshPhase.Compiling)
            {
                if (s_CompilingQuietUpdates == 0)
                {
                    s_CompilingQuietSinceEditorTime = EditorApplication.timeSinceStartup;
                }

                s_CompilingQuietUpdates++;
                if (s_CompilingQuietUpdates >= COMPILING_QUIET_UPDATES
                    && EditorApplication.timeSinceStartup - s_CompilingQuietSinceEditorTime >= REFRESH_GRACE_SECONDS)
                {
                    MarkRefreshReady("Script compilation finished without assembly reload");
                }
            }
        }
#endif

        internal static string PhaseToString(RefreshPhase phase)
        {
            return phase switch
            {
                RefreshPhase.Requested => "requested",
                RefreshPhase.RefreshingAssets => "refreshing_assets",
                RefreshPhase.Compiling => "compiling",
                RefreshPhase.Reloading => "reloading",
                RefreshPhase.Ready => "ready",
                RefreshPhase.Failed => "failed",
                _ => ""
            };
        }

        internal static RefreshPhase ParsePhase(string phase)
        {
            return phase switch
            {
                "requested" => RefreshPhase.Requested,
                "refreshing_assets" => RefreshPhase.RefreshingAssets,
                "compiling" => RefreshPhase.Compiling,
                "reloading" => RefreshPhase.Reloading,
                "ready" => RefreshPhase.Ready,
                "failed" => RefreshPhase.Failed,
                _ => RefreshPhase.None
            };
        }

#if UNITY_EDITOR
        private static async Task ProcessCompileRuntimeREPL(HttpListenerContext context)
        {
            var message = await ConsoleHttpServiceDependencies.ReadRequestBodyAsync(context);

            var result = "";
            string uuid = "";

            try
            {
                var req = JsonUtility.FromJson<CompileREPLRequest>(message);
                if (await RejectVersionMismatch(context, req?.packageVersion, req?.uuid))
                {
                    return;
                }

                var code = req.content ?? "";
                var defines = req.defines ?? "";
                var defaultUsing = req.defaultUsing ?? "";
                uuid = req.uuid ?? "";
                var targetIP = req.targetIP ?? "";
                var targetPort = req.targetPort ?? "";
                var runtimeDllPath = req.runtimeDllPath ?? "";
                var reset = req.reset;
                var isEphemeral = req.ephemeral && !reset;

                ConsoleLog.Debug($"Runtime compile request: codeLength={code.Length}, session={uuid}, target={targetIP}:{targetPort}, runtimeDllPath={runtimeDllPath}, reset={reset}, ephemeral={isEphemeral}");

                if (string.IsNullOrWhiteSpace(targetIP) || string.IsNullOrWhiteSpace(targetPort))
                {
                    await WriteEnvelopeResponseAsync(context, Refuse("A Player target is required for runtime execution.", uuid), "RuntimeCompile");
                    return;
                }

                if (reset)
                {
                    if (string.IsNullOrEmpty(uuid))
                    {
                        throw new InvalidOperationException("Runtime reset requires a non-empty session id.");
                    }

                    var (_, failure) = await FetchPlayerBuildGuid(targetIP, targetPort);
                    if (failure != null)
                    {
                        await WriteEnvelopeResponseAsync(context, Refuse(failure, uuid), "RuntimeCompile");
                        return;
                    }

                    var resetResult = await ForwardReset(targetIP, targetPort, uuid);
                    if (resetResult.Ok)
                    {
                        s_ReplServiceRegistry.ResetSessionState(uuid);
                    }
                    await WriteEnvelopeResponseAsync(context,
                        BuildRuntimeCompileEnvelope(s_ReplServiceRegistry, uuid, "", false, "", resetResult), "RuntimeCompile");
                    return;
                }
                else
                {
                    // Resolved before compiling rather than after: the question is what to
                    // compile against, so there is nothing to learn from compiling first.
                    var (refusal, compileSetPath, registeredBuildGuid) = await ResolveRuntimeCompileSet(targetIP, targetPort, runtimeDllPath, uuid);
                    if (!isEphemeral && (refusal == null || registeredBuildGuid != null))
                    {
                        // Keep the build binding even when its first submission needs a
                        // decision, so completion picks up a later registration immediately.
                        s_ReplServiceRegistry.UseRuntimeCompileSet(uuid, compileSetPath, registeredBuildGuid);
                    }
                    if (refusal != null)
                    {
                        await WriteEnvelopeResponseAsync(context, refusal, "RuntimeCompile");
                        return;
                    }

                    byte[] compileBytes;
                    string compileScriptClsName;
                    string errorMsg;
                    string compilerNotice;
                    string sessionGeneration = "";
                    int submissionId = -1;
                    if (isEphemeral)
                    {
                        (compileBytes, compileScriptClsName, errorMsg, compilerNotice) =
                            CompileRuntimeStateless(compileSetPath, code, defines, defaultUsing);
                    }
                    else
                    {
                        using var compilerLease = s_ReplServiceRegistry.BorrowRuntimeREPLCompiler(uuid, compileSetPath, s_RuntimeREPLCompilerGenerator);
                        sessionGeneration = compilerLease.SessionGeneration;
                        var compiler = compilerLease.Compiler;
                        (compileBytes, compileScriptClsName, errorMsg) = compiler.Compile(code, defines, defaultUsing);
                        compilerNotice = ConsumeCompilerNotice(compiler);
                        if (compileBytes != null
                            && Executor.REPLExecutor.TryParseTrailingSubmissionId(compileScriptClsName, out var parsedSubmissionId))
                        {
                            submissionId = parsedSubmissionId;
                        }
                    }

                    if (!string.IsNullOrEmpty(errorMsg))
                    {
                        result = $"Compile failed: {errorMsg}";
                    }
                    else if (compileBytes == null)
                    {
                        result = compilerNotice ?? "";
                    }
                    else
                    {
                        var forward = await PostDllToPlayer(targetIP, targetPort, uuid, compileBytes, compileScriptClsName,
                            isEphemeral, sessionGeneration, submissionId);
                        var forwardEnvelope = BuildRuntimeCompileEnvelope(
                            s_ReplServiceRegistry,
                            uuid,
                            sessionGeneration,
                            isEphemeral,
                            compilerNotice,
                            forward);
                        await WriteEnvelopeResponseAsync(context, forwardEnvelope, "RuntimeCompile");
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                result = $"Compile failed, {e}";
            }

            var envelope = s_EnvelopeFactory.CreateTextEnvelope("execute", result, uuid);
            await WriteEnvelopeResponseAsync(context, envelope, "RuntimeCompile");
        }
#endif

        internal static async Task<bool> RejectVersionMismatch(HttpListenerContext context, string version, string uuid)
        {
            var failure = ConsoleServiceConfig.VersionError(version);
            if (failure == null)
            {
                return false;
            }

            // Older Editors discard ok/type and reclassify the text when forwarding a Player response.
            await WriteEnvelopeResponseAsync(context, Refuse(ConsoleLog.Format($"Execution error: {failure}"), uuid), "Version");
            return true;
        }

        internal readonly struct PlayerExecuteResponse
        {
            public readonly bool Ok;
            public readonly string Type;
            public readonly string Text;
            public readonly string ErrorCode;

            public PlayerExecuteResponse(bool ok, string type, string text, string errorCode)
            {
                Ok = ok;
                Type = type ?? "";
                Text = text ?? "";
                ErrorCode = errorCode ?? "";
            }
        }

        internal static int ResolveRuntimeSubmissionId(ExecuteREPLRequest req, string className)
        {
            // Direct compiled payloads carry the sequence in the class name, not a compiler generation.
            if (!string.IsNullOrEmpty(req.sessionGeneration) && req.submissionId >= 0)
            {
                return req.submissionId;
            }

            return Executor.REPLExecutor.TryParseTrailingSubmissionId(className, out var parsedId)
                ? parsedId
                : -1;
        }

        internal static HttpResponseEnvelope CreateSessionExpiredEnvelope(string text, string uuid)
        {
            var normalized = text ?? string.Empty;
            var summary = string.IsNullOrWhiteSpace(normalized) ? "Session expired" : normalized.Trim();
            var dataJson = JsonUtility.ToJson(new ExecuteErrorResponseData
            {
                text = normalized,
                errorCode = ReplServiceRegistry.SESSION_EXPIRED_ERROR_CODE
            });
            return s_EnvelopeFactory.CreateEnvelope(false, "execute", "runtime_error", summary, uuid, dataJson);
        }

#if UNITY_EDITOR
        internal static HttpResponseEnvelope BuildRuntimeCompileEnvelope(
            ReplServiceRegistry registry,
            string uuid,
            string sessionGeneration,
            bool isEphemeral,
            string compilerNotice,
            PlayerExecuteResponse forward)
        {
            var combined = CombineCompilerNotice(compilerNotice, forward.Text);
            if (!isEphemeral
                && !forward.Ok
                && forward.Type == "runtime_error"
                && string.Equals(forward.ErrorCode, ReplServiceRegistry.SESSION_EXPIRED_ERROR_CODE, StringComparison.Ordinal))
            {
                registry?.InvalidateRuntimeCompilerGeneration(uuid, sessionGeneration);
                return CreateSessionExpiredEnvelope(combined, uuid);
            }

            var summary = string.IsNullOrWhiteSpace(combined) ? (forward.Ok ? "OK" : "Execution failed") : combined.Trim();
            return s_EnvelopeFactory.CreateEnvelope(forward.Ok, "execute", forward.Type, summary, uuid,
                JsonUtility.ToJson(new TextResponseData { text = combined }));
        }

        internal static PlayerExecuteResponse ParseExecuteResponse(string responseText)
        {
            try
            {
                var envelope = JsonUtility.FromJson<HttpResponseEnvelope>(responseText);
                if (envelope != null && envelope.stage == "execute" && envelope.dataJson != null)
                {
                    var data = JsonUtility.FromJson<ExecuteErrorResponseData>(envelope.dataJson);
                    var text = data?.text ?? envelope.summary ?? string.Empty;
                    var errorCode = data?.errorCode ?? string.Empty;
                    return new PlayerExecuteResponse(envelope.ok, envelope.type, text, errorCode);
                }
            }
            catch (Exception e)
            {
                ConsoleLog.Warning($"Failed to parse execute response envelope JSON: {e}");
            }

            return new PlayerExecuteResponse(false, "runtime_error", "Invalid Player response. Upgrade the package and rebuild the Player.", "");
        }

        /// <summary>
        /// The compile set a submission for the player at <paramref name="ip"/> is compiled
        /// against, or the response to send instead of compiling it.
        ///
        /// A caller that names its own set is taken at its word, unless the set names a
        /// different build than the player's. Otherwise the player's build is looked up in
        /// <see cref="CompileSetStore"/>: a registered set is used, a skipped build compiles
        /// unaligned, and a build nothing was decided for is refused until one of the two
        /// is. The player must report a valid build identity before the submission is
        /// compiled and forwarded to it.
        ///
        /// The player is asked on every submission rather than once per session: a session
        /// outlives the player it was opened against, and a player restarted from another
        /// build is the case this exists to catch.
        /// </summary>
        private static async Task<(HttpResponseEnvelope refusal, string compileSetPath, string registeredBuildGuid)> ResolveRuntimeCompileSet(string ip, string port, string runtimeDllPath, string uuid)
        {
            if (string.IsNullOrEmpty(ip))
            {
                return (null, runtimeDllPath, null);
            }

            var setBuildGuid = CompileSetStore.ReadBuildGuid(runtimeDllPath);
            var (playerBuildGuid, failure) = await FetchPlayerBuildGuid(ip, port);
            if (failure != null)
            {
                // Worded and classified as the forward failure it stands in for.
                var text = ConsoleLog.Format($"Forward failed: could not reach the player at {ip}:{port} to read its build: {failure}");
                return (s_EnvelopeFactory.CreateTextEnvelope("execute", text, uuid), null, null);
            }

            if (!string.IsNullOrEmpty(runtimeDllPath) && string.IsNullOrEmpty(setBuildGuid))
            {
                // A caller may explicitly supply unaligned DLLs, but the target
                // still has to identify itself using the current health protocol.
                return (null, runtimeDllPath, null);
            }

            if (setBuildGuid != null)
            {
                return CompileSetStore.SameBuild(playerBuildGuid, setBuildGuid)
                    ? (null, runtimeDllPath, null)
                    : (Refuse(DescribeBuildMismatch(playerBuildGuid, setBuildGuid, runtimeDllPath), uuid), null, null);
            }

            if (CompileSetStore.TryLookup(playerBuildGuid, out var setDirectory))
            {
                return (null, setDirectory ?? "", playerBuildGuid);
            }

            return (Refuse("[REPL ALIGNMENT REQUIRED]\n" +
                           $"This player is build {playerBuildGuid}, and this editor has no compile set registered for it.\n" +
                           "Register the CSharpConsoleCompileSet.zip exported for that build (Library/CSharpConsoleCompileSet.zip by default, configurable in Project Settings > C# Console) as a file path or a URL, or skip alignment for this build.", uuid), null, playerBuildGuid);
        }
#endif

        /// <summary>
        /// Typed here, where it is known to be a refusal, rather than left for
        /// CreateTextEnvelope to recognise: that classifier also reads every editor-mode result.
        /// </summary>
        private static HttpResponseEnvelope Refuse(string text, string uuid)
        {
            return s_EnvelopeFactory.CreateEnvelope(false, "execute", "validation_error", text, uuid,
                JsonUtility.ToJson(new TextResponseData { text = text }));
        }

#if UNITY_EDITOR
        private static string DescribeBuildMismatch(string playerBuildGuid, string setBuildGuid, string setDirectory)
        {
            return "[REPL REFUSED]\n" +
                   "The compile set is not from the build this player is running.\n" +
                   $"  player was built as {playerBuildGuid}\n" +
                   $"  compile set is from {setBuildGuid} ({setDirectory})\n" +
                   "Compiling against it would use another build's symbols and assemblies.\n" +
                   "Use the compile set exported for the player that is running (Library/CSharpConsoleCompileSet.zip by default, configurable in Project Settings > C# Console).";
        }

        /// <summary>
        /// Registers a compile set for a player build, or records that the build is to be
        /// compiled for without one. Either decision is kept by this editor, so it is made
        /// once per build rather than by every caller.
        ///
        /// The body is the zip, or empty with skip=true. With targetIP/targetPort the player
        /// is asked which build it is: a skip applies to that build, and a zip from any
        /// other build is refused rather than registered where it would never be used.
        /// </summary>
        private static async Task ProcessCompileSet(HttpListenerContext context)
        {
            HttpResponseEnvelope response;
            try
            {
                var query = context.Request.QueryString;
                var targetIP = query["targetIP"] ?? "";
                var targetPort = query["targetPort"] ?? "";
                var skip = string.Equals(query["skip"], "true", StringComparison.OrdinalIgnoreCase);

                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);

                var (playerBuildGuid, failure) = string.IsNullOrEmpty(targetIP)
                    ? ((string)null, (string)null)
                    : await FetchPlayerBuildGuid(targetIP, targetPort);
                // An explicitly addressed player must answer before its build can be
                // checked. Only requests without a target may register a set offline.
                response = failure != null
                    ? CompileSetFailure("validation_error",
                        $"Could not decide alignment: the player at {targetIP}:{targetPort} could not be reached to read its build: {failure}")
                    : skip
                        ? SkipCompileSet(playerBuildGuid)
                        : RegisterCompileSet(body.ToArray(), playerBuildGuid);
            }
            catch (Exception e)
            {
                ConsoleLog.Error($"CompileSet exception: {e}");
                response = CompileSetFailure("system_error", e.Message);
            }

            await WriteEnvelopeResponseAsync(context, response, "CompileSet");
        }

        private static HttpResponseEnvelope SkipCompileSet(string playerBuildGuid)
        {
            if (playerBuildGuid == null)
            {
                return CompileSetFailure("validation_error", "Skipping alignment requires targetIP and targetPort identifying a running Player.");
            }

            CompileSetStore.Skip(playerBuildGuid);
            var data = new CompileSetResponse { buildGuid = playerBuildGuid, skipped = true };
            return s_EnvelopeFactory.CreateEnvelope(true, "bootstrap", "ok", $"Build {playerBuildGuid} will be compiled for without alignment.", "", JsonUtility.ToJson(data));
        }

        private static HttpResponseEnvelope RegisterCompileSet(byte[] zipBytes, string playerBuildGuid)
        {
            if (zipBytes.Length == 0)
            {
                return CompileSetFailure("validation_error", "The request carried no zip. Send the CSharpConsoleCompileSet.zip exported for the build (Library/CSharpConsoleCompileSet.zip by default, configurable in Project Settings > C# Console), or skip=true.");
            }

            var setBuildGuid = CompileSetStore.ReadBuildGuid(zipBytes);
            if (!CompileSetStore.IsValidBuildGuid(setBuildGuid))
            {
                return CompileSetFailure("validation_error", $"This zip does not name the build it came from ({CompileSetStore.GuidFileName} is missing at its root). Use the CSharpConsoleCompileSet.zip exported for the player (Library/CSharpConsoleCompileSet.zip by default, configurable in Project Settings > C# Console).");
            }

            if (playerBuildGuid != null && !CompileSetStore.SameBuild(playerBuildGuid, setBuildGuid))
            {
                return CompileSetFailure("validation_error", $"Not registered: this zip is from build {setBuildGuid}, but the player is build {playerBuildGuid}. Use the zip exported for the player that is running (Library/CSharpConsoleCompileSet.zip by default, configurable in Project Settings > C# Console).");
            }

            var setDirectory = CompileSetStore.ExtractCompileSet(zipBytes);
            CompileSetStore.Register(setBuildGuid, setDirectory);
            var data = new CompileSetResponse { buildGuid = setBuildGuid, runtimeDllPath = setDirectory };
            return s_EnvelopeFactory.CreateEnvelope(true, "bootstrap", "ok", $"Registered the compile set for build {setBuildGuid}.", "", JsonUtility.ToJson(data));
        }

        private static HttpResponseEnvelope CompileSetFailure(string type, string message)
        {
            return s_EnvelopeFactory.CreateEnvelope(false, "bootstrap", type, message, "", JsonUtility.ToJson(new CompileSetResponse { error = message }));
        }

        /// <summary>
        /// The valid build GUID the player reports, or the reason its identity could
        /// not be verified. A player without the current health contract must be rebuilt.
        /// </summary>
        private static async Task<(string buildGuid, string failure)> FetchPlayerBuildGuid(string ip, string port)
        {
            try
            {
                // 2.5 /health can evict idle sessions. Probe a distinct route with no unread body.
                using var response = await PostJsonToPlayer(ip, port, "health/probe", "");
                if (!response.IsSuccessStatusCode)
                {
                    return (null, $"health/probe answered {(int)response.StatusCode} {response.ReasonPhrase}. Upgrade the package and rebuild the Player.");
                }

                var envelope = JsonUtility.FromJson<HttpResponseEnvelope>(await response.Content.ReadAsStringAsync());
                var health = envelope == null || string.IsNullOrEmpty(envelope.dataJson)
                    ? null
                    : JsonUtility.FromJson<HealthResponse>(envelope.dataJson);
                if (envelope == null || !envelope.ok || health == null || !health.ok || health.isEditor)
                {
                    return (null, "health answered without valid player data");
                }

                var versionError = ConsoleServiceConfig.VersionError(health.packageVersion);
                if (versionError != null)
                {
                    return (null, versionError);
                }

                return CompileSetStore.IsValidBuildGuid(health.buildGuid)
                    ? (health.buildGuid, null)
                    : (null, "player health has no valid build GUID; rebuild the Player with the matching package version");
            }
            catch (Exception e)
            {
                // Mono pads a socket error's message with NULs.
                return (null, e.GetBaseException().Message.TrimEnd('\0').Trim());
            }
        }

        private static Task<PlayerExecuteResponse> PostDllToPlayer(string ip, string port, string uuid, byte[] dllBytes,
            string className, bool ephemeral, string sessionGeneration, int submissionId)
        {
            var request = new ExecuteREPLRequest
            {
                packageVersion = ConsoleServiceConfig.PackageVersion,
                dllBase64 = Convert.ToBase64String(dllBytes),
                className = className,
                uuid = uuid,
                reset = false,
                ephemeral = ephemeral,
                sessionGeneration = sessionGeneration ?? "",
                submissionId = submissionId
            };
            return PostToPlayer(ip, port, request, "DLL");
        }

        private static Task<PlayerExecuteResponse> ForwardReset(string ip, string port, string uuid)
        {
            var request = new ForwardResetRequest
            {
                packageVersion = ConsoleServiceConfig.PackageVersion,
                uuid = uuid,
                reset = true
            };
            return PostToPlayer(ip, port, request, "reset");
        }

        private static async Task<PlayerExecuteResponse> PostToPlayer<T>(string ip, string port, T request, string debugLabel)
        {
            try
            {
                using var response = await PostJsonToPlayer(ip, port, "execute", JsonUtility.ToJson(request));
                var responseText = await response.Content.ReadAsStringAsync();
                var parsed = ParseExecuteResponse(responseText);
                if (!response.IsSuccessStatusCode)
                {
                    var text = ConsoleLog.Format($"Forward failed: {(int)response.StatusCode} {response.ReasonPhrase}: {parsed.Text}");
                    return new PlayerExecuteResponse(false, "runtime_error", text, "");
                }

                ConsoleLog.Debug($"Forwarded {debugLabel} to {ip}:{port}, response={responseText}");
                return parsed;
            }
            catch (Exception ex)
            {
                var text = ConsoleLog.Format($"Forward failed: {ex}");
                return new PlayerExecuteResponse(false, "runtime_error", text, "");
            }
        }

        /// <summary>A player's routes answer 405 to a GET and 415 to a body with no content type.</summary>
        private static async Task<HttpResponseMessage> PostJsonToPlayer(string ip, string port, string route, string json)
        {
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return await s_HttpClient.PostAsync($"http://{ip}:{port}/CSharpConsole/{route}", content);
        }

        private static string ResolveRuntimeDefinesPath(string extractDir)
        {
            if (string.IsNullOrEmpty(extractDir))
            {
                return "";
            }

            var runtimeDefinesPath = Path.Combine(extractDir, CompileSetStore.DefinesFileName);
            return File.Exists(runtimeDefinesPath) ? runtimeDefinesPath : "";
        }

        private static async Task ProcessUploadDlls(HttpListenerContext context)
        {
            HttpResponseEnvelope response;
            try
            {
                using var ms = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(ms);
                var zipBytes = ms.ToArray();

                if (zipBytes.Length == 0)
                {
                    response = s_EnvelopeFactory.CreateEnvelope(false, "bootstrap", "validation_error", "empty request body", "", JsonUtility.ToJson(new UploadDllsResponse { error = "empty request body" }));
                    await WriteEnvelopeResponseAsync(context, response, "UploadDlls");
                    return;
                }

                ConsoleLog.Debug($"UploadDlls received {zipBytes.Length} bytes");

                var extractDir = CompileSetStore.ExtractUpload(zipBytes);
                var runtimeDefinesPath = ResolveRuntimeDefinesPath(extractDir);
                var data = new UploadDllsResponse
                {
                    runtimeDllPath = extractDir,
                    runtimeDefinesPath = runtimeDefinesPath
                };

                ConsoleLog.Debug($"UploadDlls result: dllPath={extractDir}, runtimeDefinesPath={runtimeDefinesPath}");
                response = s_EnvelopeFactory.CreateEnvelope(true, "bootstrap", "ok", "Runtime DLL directory uploaded", "", JsonUtility.ToJson(data));
            }
            catch (Exception e)
            {
                ConsoleLog.Error($"UploadDlls exception: {e}");
                response = s_EnvelopeFactory.CreateEnvelope(false, "bootstrap", "system_error", e.Message, "", JsonUtility.ToJson(new UploadDllsResponse { error = e.Message }));
            }

            await WriteEnvelopeResponseAsync(context, response, "UploadDlls");
        }
#endif

        private static async Task ProcessExecuteRuntimeREPL(HttpListenerContext context)
        {
            var message = await ConsoleHttpServiceDependencies.ReadRequestBodyAsync(context);
            HttpResponseEnvelope response;
            string uuid = null;
            try
            {
                var req = JsonUtility.FromJson<ExecuteREPLRequest>(message);
                if (await RejectVersionMismatch(context, req?.packageVersion, req?.uuid))
                {
                    return;
                }

                uuid = req.uuid;
                if (req.reset)
                {
                    s_ReplServiceRegistry.ResetSessionState(uuid);
                    response = s_EnvelopeFactory.CreateTextEnvelope("execute", "Reset Success!", uuid);
                }
                else
                {
                    var dllBase64 = req.dllBase64 ?? "";
                    var className = req.className ?? "";
                    var isEphemeral = req.ephemeral;
                    ConsoleLog.Debug($"Execute request: dllLength={dllBase64.Length}, class={className}, session={uuid}, reset={req.reset}, ephemeral={isEphemeral}");
                    if (string.IsNullOrEmpty(dllBase64))
                    {
                        response = s_EnvelopeFactory.CreateTextEnvelope("execute", "No dll data", uuid);
                    }
                    else
                    {
                        var executeOutcome = await MainThreadRequestRunner.RunOnMainThreadAsync(async () =>
                        {
                            var dllBytes = Convert.FromBase64String(dllBase64);
                            if (isEphemeral)
                            {
                                var ephemeralResult = await Executor.REPLExecutor.ExecuteEphemeralAsync(dllBytes, className);
                                return (expired: false, text: ephemeralResult?.ToString() ?? "");
                            }

                            var effectiveSubmissionId = ResolveRuntimeSubmissionId(req, className);
                            if (!s_ReplServiceRegistry.TryAcquireRuntimeExecutorForSubmission(
                                uuid,
                                req.sessionGeneration,
                                effectiveSubmissionId,
                                s_RuntimeREPLExecutorGenerator,
                                out var executorSlot,
                                out var sessionError))
                            {
                                return (expired: true, text: sessionError);
                            }

                            var execResult = await executorSlot.Executor.ExecuteAsync(dllBytes, className);
                            s_ReplServiceRegistry.RecordRuntimeSubmissionExecuted(executorSlot, effectiveSubmissionId);
                            return (expired: false, text: execResult?.ToString() ?? "");
                        });

                        response = executeOutcome.expired
                            ? CreateSessionExpiredEnvelope(executeOutcome.text, uuid)
                            : s_EnvelopeFactory.CreateTextEnvelope("execute", executeOutcome.text, uuid);
                    }
                }
            }
            catch (Exception e)
            {
                response = s_EnvelopeFactory.CreateTextEnvelope("execute", ConsoleLog.Format($"Execute exception: {e}"), uuid);
            }

            await WriteEnvelopeResponseAsync(context, response, "Execute");
        }
    }
}
