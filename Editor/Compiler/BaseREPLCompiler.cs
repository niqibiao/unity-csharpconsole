using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Permissions;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using Zh1Zh1.CSharpConsole.Interface;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using UnityEngine;

namespace Zh1Zh1.CSharpConsole.Editor.Compiler
{
    /// <summary>
    /// Roslyn script compiler.
    /// - Supports predefined usings and cached user usings.
    /// - Uses ScriptCompilation for REPL state across submissions.
    /// - Shares native PE metadata across sessions via <see cref="SharedMetadataReferenceCache"/>.
    /// - Supports stateless compilation reusing <see cref="StatelessSeedCache"/> ReferenceManager.
    /// - Configures TopLevelBinderFlags so private member access can compile.
    /// - Post-processes the output assembly to inject SecurityPermission(SkipVerification) so Mono skips JIT verification.
    /// - Supports runtimeDllPath to replace editor assembly references with player assemblies.
    /// </summary>
    public class BaseREPLCompiler : IREPLCompiler, IREPLCompilerNoticeProvider, IREPLCompletionProvider, IDisposable
    {
        public const int MAX_SUBMISSION_ID = REPLExecutorLimits.MAX_SUBMISSION_ID;

        private const string AccessibilityFallbackNoticeText =
            "[REPL NOTICE]\n" +
            "Symbol conflict detected: this submission was recompiled with standard C# accessibility.\n" +
            "Non-public member access is unavailable in this submission.\n" +
            "Later submissions still try the REPL accessibility bypass first.";

        private static long s_NextCompilerInstanceId;
        private static long s_NextEphemeralSubmissionId;

        private static readonly string[] s_DefaultUsings =
        {
            "using System;",
            "using UnityEngine;",
        };

        private static readonly HashSet<string> s_CompilerPluginAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft.CodeAnalysis",
            "Microsoft.CodeAnalysis.CSharp",
            "System.Reflection.Metadata",
            "System.Collections.Immutable",
            "System.Runtime.CompilerServices.Unsafe",
            "dnlib",
        };

        private static readonly string s_RoslynPluginDir = SafeGetAssemblyDirectory(typeof(CSharpCompilation).Assembly);
        private static readonly string s_DnlibPluginDir = SafeGetAssemblyDirectory(typeof(ModuleDefMD).Assembly);

        private readonly object m_SyncLock = new object();
        private readonly long m_InstanceId;
        private readonly string m_AssemblyPrefix;
        private readonly bool m_CacheReferences;
        private readonly string m_DefaultDefines;
        private readonly bool m_IgnoreRequestDefines;
        private readonly bool m_UseOnlyRuntimeReferences;
        private readonly string m_RuntimeDllPath;

        private int m_SubmissionId;
        private CSharpCompilation m_PreviousCompilation;
        private string m_SeedForkedFirstAssemblyName;
        private MetadataReference[] m_CachedReferences;
        private long m_CachedReferencesEpoch;
        private bool m_IncludeCompilerPluginReferences;
        private bool m_CachedIncludesCompilerPlugins;
        private readonly Dictionary<PortableExecutableReference, SharedMetadataReferenceCache.Lease> m_AcquiredLeases =
            new Dictionary<PortableExecutableReference, SharedMetadataReferenceCache.Lease>(ReferenceIdentityComparer.Instance);
        private string m_PendingNotice;
        private bool m_HasReportedAccessibilityFallback;
        private bool m_Disposed;

        private readonly HashSet<string> m_CachedUsingLines = new HashSet<string>(StringComparer.Ordinal);

        /// <param name="ignoreRequestDefines">Use <paramref name="defaultDefines"/> even when a request carries defines of its own.</param>
        /// <param name="useOnlyRuntimeReferences">Treat <paramref name="runtimeDllPath"/> as the complete reference set, without adding Editor assemblies.</param>
        public BaseREPLCompiler(string assemblyPrefix, string defaultDefines, bool cacheReferences, string runtimeDllPath = null, bool ignoreRequestDefines = false, bool useOnlyRuntimeReferences = false)
        {
            m_InstanceId = Interlocked.Increment(ref s_NextCompilerInstanceId);
            m_AssemblyPrefix = assemblyPrefix;
            m_DefaultDefines = defaultDefines ?? "";
            m_IgnoreRequestDefines = ignoreRequestDefines;
            m_UseOnlyRuntimeReferences = useOnlyRuntimeReferences;
            m_CacheReferences = cacheReferences;
            m_RuntimeDllPath = runtimeDllPath;
            ConsoleLog.Debug($"BaseREPLCompiler created: id={m_InstanceId}, assemblyPrefix={m_AssemblyPrefix}, defaultDefines={m_DefaultDefines}, cacheReferences={m_CacheReferences}, runtimeDllPath={m_RuntimeDllPath}");
        }

        /// <summary>
        /// Compiles REPL code within this stateful compiler session.
        /// </summary>
        /// <param name="code">User code.</param>
        /// <param name="defines">Preprocessor symbols separated by semicolons. Falls back to m_DefaultDefines when empty, and is ignored when m_IgnoreRequestDefines is set.</param>
        /// <param name="defaultUsing">Additional default using prefix.</param>
        public virtual (byte[] assemblyBytes, string scriptClass, string errorMsg) Compile(string code, string defines = null, string defaultUsing = null)
        {
            lock (m_SyncLock)
            {
                ThrowIfDisposed();
                m_PendingNotice = null;
                if (m_SubmissionId >= MAX_SUBMISSION_ID)
                {
                    return (null, null, "Submission buffer is full");
                }

                if (!m_IncludeCompilerPluginReferences
                    && (CodeRequestsCompilerPlugins(code) || CodeRequestsCompilerPlugins(defaultUsing)))
                {
                    m_IncludeCompilerPluginReferences = true;
                }

                var allDefineSymbols = ResolveDefineSymbols(defines, m_DefaultDefines, m_IgnoreRequestDefines);
                var parseOptions = new CSharpParseOptions(kind: SourceCodeKind.Script).WithPreprocessorSymbols(allDefineSymbols);

                var fullCode = BuildUsingPrefixLocked(defaultUsing) + (code ?? "");
                var tree = CSharpSyntaxTree.ParseText(fullCode, parseOptions);
                var root = (CompilationUnitSyntax)tree.GetRoot();

                var deDupRoot = DeDupUsings(root);
                tree = CSharpSyntaxTree.Create(deDupRoot, parseOptions);

                if (IsOnlyUsings(deDupRoot))
                {
                    // Validate before caching: a broken using cached here would poison every later submission.
                    var usingErrorMsg = ValidateUsingsLocked(deDupRoot, parseOptions);
                    if (usingErrorMsg != null)
                    {
                        return (null, null, usingErrorMsg);
                    }

                    CacheUsingsLocked(root);
                    return default;
                }

                var refs = GetReferencesLocked();

                var uniqueName = $"{m_AssemblyPrefix}{m_InstanceId}_{m_SubmissionId}";
                var assemblyName = uniqueName;
                var scriptClassName = uniqueName;
                var reuseStatelessSeed = m_PreviousCompilation == null;

                CSharpCompilation compilation;
                Microsoft.CodeAnalysis.Emit.EmitResult result;
                string splitSubmissionHint = null;
                using var ms = new MemoryStream();

                using (var seedScope = reuseStatelessSeed ? BorrowSessionSeedLocked() : null)
                {
                    compilation = CreateSubmissionCompilationLocked(
                        seedScope,
                        assemblyName,
                        scriptClassName,
                        tree,
                        refs,
                        ignoreAccessibility: true);

                    result = compilation.Emit(ms);
                    if (!result.Success && HasAmbiguityErrors(result.Diagnostics))
                    {
                        // Same-named internal types in two assemblies (e.g. DocumentFormat.OpenXml +
                        // DocumentFormat.OpenXml.Framework polyfills) only become ambiguous (CS0433 etc.)
                        // because accessibility is ignored; retry once with standard accessibility rules.
                        var strictCompilation = CreateSubmissionCompilationLocked(
                            seedScope,
                            assemblyName,
                            scriptClassName,
                            tree,
                            refs,
                            ignoreAccessibility: false);
                        ms.SetLength(0);
                        var strictResult = strictCompilation.Emit(ms);
                        if (strictResult.Success)
                        {
                            compilation = strictCompilation;
                            result = strictResult;
                            RecordAccessibilityFallbackNoticeLocked();
                        }
                        else
                        {
                            splitSubmissionHint = BuildSplitSubmissionHint(result.Diagnostics, strictResult.Diagnostics);
                        }
                    }

                    if (result.Success && reuseStatelessSeed && seedScope != null)
                    {
                        PinSeedLeasesLocked(seedScope.Slot.ReferenceLeases);
                    }
                }

                if (!result.Success)
                {
                    var errorsOnly = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
                    var resultMsg = Enumerable.Aggregate(errorsOnly, "", (current, diag) => current + diag);
                    if (splitSubmissionHint != null)
                    {
                        resultMsg += splitSubmissionHint;
                    }

                    return (null, null, resultMsg);
                }

                if (reuseStatelessSeed)
                {
                    m_SeedForkedFirstAssemblyName = assemblyName;
                }

                CacheUsingsLocked(root);
                m_SubmissionId++;
                Volatile.Write(ref m_PreviousCompilation, compilation);

                var assemblyBytes = PostProcess(
                    ms.ToArray(),
                    overrideAssemblyName: reuseStatelessSeed ? assemblyName : null,
                    remapSeedAssemblyName: reuseStatelessSeed ? null : m_SeedForkedFirstAssemblyName);
                return (assemblyBytes, scriptClassName, null);
            }
        }

        /// <summary>
        /// Compiles a single stateless (<c>ephemeral = true</c>) submission without creating or mutating
        /// any session state, reusing <see cref="StatelessSeedCache"/>'s bound <c>ReferenceManager</c>.
        /// </summary>
        internal static (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice) CompileStatelessCore(
            string code,
            string defines,
            string defaultUsing,
            string defaultDefines,
            string runtimeDllPath,
            bool ignoreRequestDefines,
            bool useOnlyRuntimeReferences)
        {
            var allDefineSymbols = ResolveDefineSymbols(defines, defaultDefines ?? "", ignoreRequestDefines);
            var parseOptions = new CSharpParseOptions(kind: SourceCodeKind.Script).WithPreprocessorSymbols(allDefineSymbols);

            var fullCode = BuildStatelessUsingPrefix(defaultUsing) + (code ?? "");
            var includePlugins = CodeRequestsCompilerPlugins(fullCode);
            var normalizedDir = NormalizeOptionalDirectoryPath(runtimeDllPath);

            var seedKey = new StatelessSeedCache.SeedKey(useOnlyRuntimeReferences, normalizedDir, includePlugins);
            using var seedScope = StatelessSeedCache.BorrowOrBuild(
                seedKey,
                () => AcquireReferenceSet(useOnlyRuntimeReferences, runtimeDllPath, includePlugins),
                BuildSubmissionOptions);

            var tree = CSharpSyntaxTree.ParseText(fullCode, parseOptions);
            var root = (CompilationUnitSyntax)tree.GetRoot();
            var deDupRoot = DeDupUsings(root);
            tree = CSharpSyntaxTree.Create(deDupRoot, parseOptions);

            string notice = null;
            if (IsOnlyUsings(deDupRoot))
            {
                var sb = new StringBuilder();
                foreach (var u in deDupRoot.Usings)
                {
                    sb.AppendLine(NormalizeUsingLine(u));
                }

                var usingTree = CSharpSyntaxTree.ParseText(sb.ToString(), parseOptions);
                var ignoreErrors = seedScope.Slot
                    .ForkStatelessCompilation(usingTree, "UsingValidation", ignoreAccessibility: true)
                    .GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .ToList();
                if (ignoreErrors.Count > 0 && HasAmbiguityErrors(ignoreErrors))
                {
                    var strictErrors = seedScope.Slot
                        .ForkStatelessCompilation(usingTree, "UsingValidation", ignoreAccessibility: false)
                        .GetDiagnostics()
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .ToList();
                    if (strictErrors.Count == 0)
                    {
                        return (null, null, null, AccessibilityFallbackNoticeText);
                    }
                }

                var usingErrorMsg = Enumerable.Aggregate(ignoreErrors, "", (current, diag) => current + diag);
                return usingErrorMsg.Length > 0
                    ? (null, null, usingErrorMsg, null)
                    : (null, null, null, null);
            }

            var ephemeralId = Interlocked.Increment(ref s_NextEphemeralSubmissionId);
            var ephemeralName = $"EphemeralScript_{ephemeralId}";

            var compilation = seedScope.Slot.ForkStatelessCompilation(tree, ephemeralName, ignoreAccessibility: true);
            using var ms = new MemoryStream();
            var result = compilation.Emit(ms);
            string splitSubmissionHint = null;
            if (!result.Success && HasAmbiguityErrors(result.Diagnostics))
            {
                var strictCompilation = seedScope.Slot.ForkStatelessCompilation(tree, ephemeralName, ignoreAccessibility: false);
                ms.SetLength(0);
                var strictResult = strictCompilation.Emit(ms);
                if (strictResult.Success)
                {
                    result = strictResult;
                    notice = AccessibilityFallbackNoticeText;
                }
                else
                {
                    splitSubmissionHint = BuildSplitSubmissionHint(result.Diagnostics, strictResult.Diagnostics);
                }
            }

            if (!result.Success)
            {
                var errorsOnly = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
                var resultMsg = Enumerable.Aggregate(errorsOnly, "", (current, diag) => current + diag);
                if (splitSubmissionHint != null)
                {
                    resultMsg += splitSubmissionHint;
                }

                return (null, null, resultMsg, null);
            }

            var assemblyBytes = PostProcess(ms.ToArray(), overrideAssemblyName: ephemeralName);
            return (assemblyBytes, ephemeralName, null, notice);
        }

        public string ConsumeNotice()
        {
            lock (m_SyncLock)
            {
                var notice = m_PendingNotice;
                m_PendingNotice = null;
                return notice;
            }
        }

        public void Dispose()
        {
            SharedMetadataReferenceCache.Lease[] leasesToRelease = null;
            lock (m_SyncLock)
            {
                if (m_Disposed)
                {
                    return;
                }

                m_Disposed = true;
                Volatile.Write(ref m_PreviousCompilation, null);
                m_SeedForkedFirstAssemblyName = null;
                m_CachedReferences = null;
                m_PendingNotice = null;
                m_CachedUsingLines.Clear();
                if (m_AcquiredLeases.Count > 0)
                {
                    leasesToRelease = m_AcquiredLeases.Values.ToArray();
                    m_AcquiredLeases.Clear();
                }
            }

            ReleaseLeases(leasesToRelease);
        }

        private void ThrowIfDisposed()
        {
            if (m_Disposed)
            {
                throw new ObjectDisposedException(GetType().Name);
            }
        }

        private static byte[] PostProcess(byte[] rawAssembly, string overrideAssemblyName = null, string remapSeedAssemblyName = null)
        {
            using var module = ModuleDefMD.Load(rawAssembly, new ModuleCreationOptions { TryToLoadPdbFromDisk = false });

            if (!string.IsNullOrEmpty(overrideAssemblyName))
            {
                module.Assembly.Name = overrideAssemblyName;
                module.Name = overrideAssemblyName + ".dll";
            }

            if (!string.IsNullOrEmpty(remapSeedAssemblyName))
            {
                foreach (var asmRef in module.GetAssemblyRefs())
                {
                    if (asmRef != null && string.Equals((string)asmRef.Name, StatelessSeedCache.SeedAssemblyName, StringComparison.Ordinal))
                    {
                        asmRef.Name = remapSeedAssemblyName;
                    }
                }
            }

            var namedArg = new CANamedArgument(
                false,
                module.CorLibTypes.Boolean,
                "SkipVerification",
                new CAArgument(module.CorLibTypes.Boolean, true));

            var attrType = module.Import(typeof(SecurityPermissionAttribute));
            var secDecl = new DeclSecurityUser(dnlib.DotNet.SecurityAction.RequestMinimum, new[]
            {
                new dnlib.DotNet.SecurityAttribute(attrType, new[] { namedArg })
            });

            module.Assembly.DeclSecurities.Add(secDecl);

            using var outMs = new MemoryStream();
            module.Write(outMs);
            return outMs.ToArray();
        }

        private void CacheUsingsLocked(CompilationUnitSyntax root)
        {
            foreach (var u in root.Usings)
            {
                m_CachedUsingLines.Add(NormalizeUsingLine(u));
            }
        }

        private static string NormalizeUsingLine(UsingDirectiveSyntax u)
        {
            var line = u.ToFullString().Trim();
            if (!line.EndsWith(";", StringComparison.Ordinal))
                line += ";";
            return line;
        }

        internal static CSharpCompilationOptions BuildSubmissionOptions(string scriptClassName, bool ignoreAccessibility)
        {
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Release)
                .WithMetadataImportOptions(MetadataImportOptions.All)
                .WithAllowUnsafe(true)
                .WithScriptClassName(scriptClassName);
            if (ignoreAccessibility)
                SetIgnoreAccessibility(options);
            return options;
        }

        internal static void EnsureIgnoreAccessibilityOption(CSharpCompilationOptions options)
        {
            if (options == null || s_TopLevelBinderFlags == null)
            {
                return;
            }

            var currentFlags = s_GetTopLevelBinderFlags != null
                ? s_GetTopLevelBinderFlags(options)
                : (s_TopLevelBinderFlags.GetValue(options) is uint flags ? flags : 0u);
            if (currentFlags == IGNORE_ACCESSIBILITY_BINDER_FLAG)
            {
                return;
            }

            SetIgnoreAccessibility(options);
        }

        // Error ids that indicate same-named types/members colliding across assemblies —
        // typically internal polyfills that are only visible because accessibility is ignored.
        private static readonly string[] s_AmbiguityErrorIds = { "CS0433", "CS0104", "CS0229" };

        private static readonly string[] s_AccessibilityErrorIds = { "CS0122", "CS1540", "CS0271", "CS0272" };

        private static bool HasAmbiguityErrors(IEnumerable<Diagnostic> diagnostics)
        {
            return diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && s_AmbiguityErrorIds.Contains(d.Id));
        }

        private void RecordAccessibilityFallbackNoticeLocked()
        {
            if (m_HasReportedAccessibilityFallback)
                return;

            m_HasReportedAccessibilityFallback = true;
            m_PendingNotice = AccessibilityFallbackNoticeText;
        }

        /// <summary>
        /// Detects the split-fixable mixed failure: the accessibility-ignoring compile hit a
        /// cross-assembly ambiguity while the strict retry was blocked by non-public access at a
        /// different code location. Such a submission works when split in two, so return a hint;
        /// otherwise (same location, or strict failed for unrelated reasons) return null.
        /// </summary>
        private static string BuildSplitSubmissionHint(IEnumerable<Diagnostic> ignoreDiagnostics, IEnumerable<Diagnostic> strictDiagnostics)
        {
            var strictErrors = strictDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (strictErrors.Count == 0 || strictErrors.Any(d => s_AmbiguityErrorIds.Contains(d.Id)))
                return null;

            var ambiguitySpans = ignoreDiagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error && s_AmbiguityErrorIds.Contains(d.Id))
                .Select(d => d.Location.SourceSpan)
                .ToList();

            var accessibilityBlockedElsewhere = strictErrors.Any(d =>
                s_AccessibilityErrorIds.Contains(d.Id)
                && !ambiguitySpans.Any(span => span.IntersectsWith(d.Location.SourceSpan)));
            if (!accessibilityBlockedElsewhere)
                return null;

            return "\n\n[REPL ACTION REQUIRED]\n" +
                "Split this code into two REPL submissions:\n" +
                "  1. Submit the expression that uses the ambiguous type first.\n" +
                "  2. Submit the non-public member access separately afterward.\n" +
                "\n" +
                "Reason: ignoring accessibility exposed same-named types from multiple assemblies. " +
                "Standard accessibility resolved that ambiguity, but then correctly blocked the " +
                "non-public member access.";
        }

        /// <summary>
        /// Compiles the using directives alone (normalized with trailing semicolons) and returns
        /// the aggregated error message, or null when they are all valid.
        /// </summary>
        private string ValidateUsingsLocked(CompilationUnitSyntax root, CSharpParseOptions parseOptions)
        {
            var sb = new StringBuilder();
            foreach (var u in root.Usings)
                sb.AppendLine(NormalizeUsingLine(u));

            var tree = CSharpSyntaxTree.ParseText(sb.ToString(), parseOptions);

            var errors = GetUsingValidationErrorsLocked(tree, ignoreAccessibility: true);
            if (errors.Count > 0 && HasAmbiguityErrors(errors))
            {
                // Same fallback as Compile: e.g. "using static X;" where X is dual-defined
                // internal/public across assemblies is only ambiguous when accessibility is ignored.
                var strictErrors = GetUsingValidationErrorsLocked(tree, ignoreAccessibility: false);
                if (strictErrors.Count == 0)
                {
                    RecordAccessibilityFallbackNoticeLocked();
                    return null;
                }
            }

            var errorMsg = Enumerable.Aggregate(errors, "", (current, diag) => current + diag);
            return errorMsg.Length > 0 ? errorMsg : null;
        }

        private List<Diagnostic> GetUsingValidationErrorsLocked(SyntaxTree tree, bool ignoreAccessibility)
        {
            var refs = GetReferencesLocked();
            using var seedScope = m_PreviousCompilation == null ? BorrowSessionSeedLocked() : null;
            var compilation = CreateSubmissionCompilationLocked(
                seedScope,
                "UsingValidation",
                "UsingValidation",
                tree,
                refs,
                ignoreAccessibility);

            return compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        }

        private CSharpCompilation CreateSubmissionCompilationLocked(
            StatelessSeedCache.SeedBorrowScope seedScope,
            string assemblyName,
            string scriptClassName,
            SyntaxTree tree,
            MetadataReference[] refs,
            bool ignoreAccessibility)
        {
            if (seedScope != null)
            {
                return seedScope.Slot.ForkStatelessCompilation(tree, scriptClassName, ignoreAccessibility);
            }

            return CSharpCompilation.CreateScriptCompilation(
                assemblyName,
                tree,
                refs,
                BuildSubmissionOptions(scriptClassName, ignoreAccessibility),
                m_PreviousCompilation,
                typeof(object));
        }

        private StatelessSeedCache.SeedBorrowScope BorrowSessionSeedLocked()
        {
            var normalizedDir = NormalizeOptionalDirectoryPath(m_RuntimeDllPath);
            var seedKey = new StatelessSeedCache.SeedKey(
                m_UseOnlyRuntimeReferences,
                normalizedDir,
                m_IncludeCompilerPluginReferences);
            return StatelessSeedCache.BorrowOrBuild(
                seedKey,
                () => AcquireReferenceSet(m_UseOnlyRuntimeReferences, m_RuntimeDllPath, m_IncludeCompilerPluginReferences),
                BuildSubmissionOptions);
        }

        private static bool IsOnlyUsings(CompilationUnitSyntax root)
        {
            return root.Usings.Count > 0 && root.Members.Count == 0;
        }

        private static CompilationUnitSyntax DeDupUsings(CompilationUnitSyntax root)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var uniqueUsings = new List<UsingDirectiveSyntax>();
            foreach (var u in root.Usings)
            {
                var ns = u.Name?.ToString() ?? "";
                if (string.IsNullOrEmpty(ns) || seen.Contains(ns))
                    continue;
                seen.Add(ns);
                uniqueUsings.Add(u);
            }
            return root.WithUsings(SyntaxFactory.List(uniqueUsings));
        }

        private string BuildUsingPrefixLocked(string extraUsings)
        {
            var sb = new StringBuilder();

            foreach (var u in m_CachedUsingLines)
                sb.AppendLine(u);

            if (!string.IsNullOrEmpty(extraUsings))
            {
                var extraUsingLines = extraUsings.Split('\n');
                foreach (var u in extraUsingLines)
                {
                    if (!m_CachedUsingLines.Contains(u))
                        sb.AppendLine(u);
                }
            }

            foreach (var u in s_DefaultUsings)
            {
                if (!m_CachedUsingLines.Contains(u))
                    sb.AppendLine(u);
            }

            return sb.ToString();
        }

        private static string BuildStatelessUsingPrefix(string extraUsings)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(extraUsings))
            {
                var extraUsingLines = extraUsings.Split('\n');
                foreach (var u in extraUsingLines)
                {
                    sb.AppendLine(u);
                }
            }

            foreach (var u in s_DefaultUsings)
            {
                sb.AppendLine(u);
            }

            return sb.ToString();
        }

        private MetadataReference[] GetReferencesLocked()
        {
            var currentEpoch = SharedMetadataReferenceCache.CurrentEpoch;
            if (m_CacheReferences
                && m_CachedReferences != null
                && m_CachedReferencesEpoch == currentEpoch
                && m_CachedIncludesCompilerPlugins == m_IncludeCompilerPluginReferences)
            {
                return m_CachedReferences;
            }

            var (newLeases, _, _) = AcquireReferenceSet(
                m_UseOnlyRuntimeReferences,
                m_RuntimeDllPath,
                m_IncludeCompilerPluginReferences);

            var refs = new MetadataReference[newLeases.Length];
            for (var i = 0; i < newLeases.Length; i++)
            {
                refs[i] = newLeases[i].Reference;
            }

            SharedMetadataReferenceCache.Lease[] oldLeases = null;
            if (Volatile.Read(ref m_PreviousCompilation) == null && m_AcquiredLeases.Count > 0)
            {
                oldLeases = m_AcquiredLeases.Values.ToArray();
                m_AcquiredLeases.Clear();
            }

            for (var i = 0; i < newLeases.Length; i++)
            {
                var lease = newLeases[i];
                if (lease == null)
                {
                    continue;
                }

                var reference = lease.Reference;
                if (m_AcquiredLeases.ContainsKey(reference))
                {
                    lease.Dispose();
                }
                else
                {
                    m_AcquiredLeases.Add(reference, lease);
                }
            }

            ReleaseLeases(oldLeases);

            m_CachedReferencesEpoch = SharedMetadataReferenceCache.CurrentEpoch;
            m_CachedIncludesCompilerPlugins = m_IncludeCompilerPluginReferences;
            if (m_CacheReferences)
            {
                m_CachedReferences = refs;
            }

            return refs;
        }

        private void PinSeedLeasesLocked(SharedMetadataReferenceCache.Lease[] seedLeases)
        {
            if (seedLeases == null)
            {
                return;
            }

            for (var i = 0; i < seedLeases.Length; i++)
            {
                var seedLease = seedLeases[i];
                if (seedLease == null)
                {
                    continue;
                }

                var reference = seedLease.Reference;
                if (!m_AcquiredLeases.ContainsKey(reference))
                {
                    m_AcquiredLeases.Add(reference, seedLease.Retain());
                }
            }
        }

        private sealed class ReferenceIdentityComparer : IEqualityComparer<PortableExecutableReference>
        {
            public static readonly ReferenceIdentityComparer Instance = new ReferenceIdentityComparer();

            public bool Equals(PortableExecutableReference x, PortableExecutableReference y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(PortableExecutableReference obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        internal static (SharedMetadataReferenceCache.Lease[] leases, string[] customDllPaths, SharedMetadataReferenceCache.FileStamp[] customStamps) AcquireReferenceSet(
            bool useOnlyRuntimeReferences,
            string runtimeDllPath,
            bool includeCompilerPluginReferences)
        {
            var acquired = new List<SharedMetadataReferenceCache.Lease>();
            try
            {
                if (useOnlyRuntimeReferences)
                {
                    // A build's set is complete. Falling back to the Editor would make
                    // missing player APIs compile successfully and fail only at execution.
                    if (string.IsNullOrEmpty(runtimeDllPath) || !Directory.Exists(runtimeDllPath))
                    {
                        throw new DirectoryNotFoundException($"Compile-set directory does not exist: {runtimeDllPath}");
                    }

                    var dlls = Directory.GetFiles(runtimeDllPath, "*.dll", SearchOption.AllDirectories);
                    if (dlls.Length == 0)
                    {
                        throw new InvalidOperationException($"Compile set contains no assemblies: {runtimeDllPath}");
                    }

                    Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);
                    var recordedPaths = new string[dlls.Length];
                    var recordedStamps = new SharedMetadataReferenceCache.FileStamp[dlls.Length];

                    for (var i = 0; i < dlls.Length; i++)
                    {
                        var dll = dlls[i];
                        try
                        {
                            var lease = SharedMetadataReferenceCache.Acquire(dll, bypassStatThrottle: true);
                            acquired.Add(lease);
                            recordedPaths[i] = lease.FullPath;
                            recordedStamps[i] = lease.Stamp;
                        }
                        catch (Exception e)
                        {
                            throw new InvalidOperationException($"Could not read compile-set assembly '{dll}': {e.Message}", e);
                        }
                    }

                    return (acquired.ToArray(), recordedPaths, recordedStamps);
                }

                var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] customSnapshotPaths = Array.Empty<string>();
                SharedMetadataReferenceCache.FileStamp[] customSnapshotStamps = Array.Empty<SharedMetadataReferenceCache.FileStamp>();

                // 1. If runtimeDllPath is specified, collect DLLs from that directory for replacement.
                var customDlls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(runtimeDllPath) && Directory.Exists(runtimeDllPath))
                {
                    var allCustomFiles = Directory.GetFiles(runtimeDllPath, "*.dll", SearchOption.AllDirectories);
                    Array.Sort(allCustomFiles, StringComparer.OrdinalIgnoreCase);

                    var validPaths = new List<string>(allCustomFiles.Length);
                    var validStamps = new List<SharedMetadataReferenceCache.FileStamp>(allCustomFiles.Length);
                    for (var i = 0; i < allCustomFiles.Length; i++)
                    {
                        var fullCustomPath = SharedMetadataReferenceCache.NormalizePath(allCustomFiles[i]);
                        if (SharedMetadataReferenceCache.TryReadFileStamp(fullCustomPath, out var stamp))
                        {
                            validPaths.Add(fullCustomPath);
                            validStamps.Add(stamp);
                        }

                        var name = Path.GetFileNameWithoutExtension(fullCustomPath);
                        if (!customDlls.ContainsKey(name))
                        {
                            customDlls.Add(name, fullCustomPath);
                        }
                    }

                    customSnapshotPaths = validPaths.ToArray();
                    customSnapshotStamps = validStamps.ToArray();
                }

                // 2. Iterate over assemblies already loaded in the AppDomain.
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location))
                        continue;

                    var dllPath = asm.Location;
                    var name = Path.GetFileNameWithoutExtension(dllPath);

                    if (!includeCompilerPluginReferences && IsPrivateCompilerPluginAssembly(name, dllPath))
                    {
                        continue;
                    }

                    // If runtimeDllPath is specified, skip assemblies already provided by the custom DLL set so the player version is used instead.
                    if (!string.IsNullOrEmpty(runtimeDllPath) && customDlls.ContainsKey(name))
                    {
                        continue;
                    }

                    if (!addedNames.Contains(name))
                    {
                        try
                        {
                            var lease = SharedMetadataReferenceCache.Acquire(dllPath, bypassStatThrottle: false);
                            acquired.Add(lease);
                            addedNames.Add(name);
                        }
                        catch (Exception)
                        {
                            // Ignore assemblies that cannot be loaded.
                        }
                    }
                }

                // 3. Add remaining DLLs from the custom directory, including player-only assemblies.
                foreach (var kvp in customDlls)
                {
                    if (!addedNames.Contains(kvp.Key))
                    {
                        try
                        {
                            var lease = SharedMetadataReferenceCache.Acquire(kvp.Value, bypassStatThrottle: true);
                            acquired.Add(lease);
                            addedNames.Add(kvp.Key);
                        }
                        catch (Exception)
                        {
                            // Ignore assemblies that cannot be loaded.
                        }
                    }
                }

                return (acquired.ToArray(), customSnapshotPaths, customSnapshotStamps);
            }
            catch
            {
                for (var i = 0; i < acquired.Count; i++)
                {
                    acquired[i]?.Dispose();
                }

                throw;
            }
        }

        private static void ReleaseLeases(SharedMetadataReferenceCache.Lease[] leases)
        {
            if (leases == null)
            {
                return;
            }

            for (var i = 0; i < leases.Length; i++)
            {
                leases[i]?.Dispose();
            }
        }

        private static bool CodeRequestsCompilerPlugins(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            return text.IndexOf("Microsoft.CodeAnalysis", StringComparison.Ordinal) >= 0
                || text.IndexOf("dnlib", StringComparison.Ordinal) >= 0
                || text.IndexOf("System.Reflection.Metadata", StringComparison.Ordinal) >= 0
                || text.IndexOf("System.Collections.Immutable", StringComparison.Ordinal) >= 0
                || text.IndexOf("System.Runtime.CompilerServices.Unsafe", StringComparison.Ordinal) >= 0
                || text.IndexOf("Unsafe.", StringComparison.Ordinal) >= 0;
        }

        private static bool IsPrivateCompilerPluginAssembly(string assemblySimpleName, string dllPath)
        {
            if (!s_CompilerPluginAssemblyNames.Contains(assemblySimpleName))
            {
                return false;
            }

            if (string.IsNullOrEmpty(dllPath))
            {
                return false;
            }

            var normalized = dllPath.Replace('\\', '/');
            if (normalized.IndexOf("/Editor/Plugins/", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            var dir = SafeGetDirectoryName(dllPath);
            if (!string.IsNullOrEmpty(dir))
            {
                if (!string.IsNullOrEmpty(s_RoslynPluginDir) && string.Equals(dir, s_RoslynPluginDir, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(s_DnlibPluginDir) && string.Equals(dir, s_DnlibPluginDir, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string SafeGetAssemblyDirectory(Assembly assembly)
        {
            try
            {
                return assembly != null && !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location)
                    ? SafeGetDirectoryName(assembly.Location)
                    : "";
            }
            catch
            {
                return "";
            }
        }

        private static string SafeGetDirectoryName(string filePath)
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
                return dir ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static string NormalizeOptionalDirectoryPath(string rawDir)
        {
            if (string.IsNullOrWhiteSpace(rawDir))
            {
                return "";
            }

            try
            {
                return Path.GetFullPath(rawDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return rawDir;
            }
        }

        private const uint IGNORE_ACCESSIBILITY_BINDER_FLAG = (uint)1 << 22;

        // https://www.strathweb.com/2018/10/no-internalvisibleto-no-problem-bypassing-c-visibility-rules-with-roslyn/
        private static readonly PropertyInfo s_TopLevelBinderFlags =
            typeof(CSharpCompilationOptions).GetProperty("TopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly Func<CSharpCompilationOptions, uint> s_GetTopLevelBinderFlags =
            CreateTopLevelBinderFlagsGetter();

        private static readonly Action<CSharpCompilationOptions, uint> s_SetTopLevelBinderFlags =
            CreateTopLevelBinderFlagsSetter();

        private static Func<CSharpCompilationOptions, uint> CreateTopLevelBinderFlagsGetter()
        {
            var getter = s_TopLevelBinderFlags?.GetGetMethod(nonPublic: true);
            if (getter == null)
            {
                return null;
            }

            return Delegate.CreateDelegate(typeof(Func<CSharpCompilationOptions, uint>), getter, throwOnBindFailure: false)
                as Func<CSharpCompilationOptions, uint>;
        }

        private static Action<CSharpCompilationOptions, uint> CreateTopLevelBinderFlagsSetter()
        {
            var setter = s_TopLevelBinderFlags?.GetSetMethod(nonPublic: true);
            if (setter == null)
            {
                return null;
            }

            return Delegate.CreateDelegate(typeof(Action<CSharpCompilationOptions, uint>), setter, throwOnBindFailure: false)
                as Action<CSharpCompilationOptions, uint>;
        }

        private static void SetIgnoreAccessibility(CSharpCompilationOptions options)
        {
            if (s_SetTopLevelBinderFlags != null)
            {
                s_SetTopLevelBinderFlags(options, IGNORE_ACCESSIBILITY_BINDER_FLAG);
            }
            else if (s_TopLevelBinderFlags != null)
            {
                s_TopLevelBinderFlags.SetValue(options, IGNORE_ACCESSIBILITY_BINDER_FLAG);
            }
            else
            {
                ConsoleLog.Warning("TopLevelBinderFlags property not found on CSharpCompilationOptions — private member access will not work. " +
                    $"Roslyn version: {typeof(CSharpCompilationOptions).Assembly.GetName().Version}");
            }
        }

        private static string[] ResolveDefineSymbols(string defines, string defaultDefines, bool ignoreRequestDefines)
        {
            var str = ignoreRequestDefines || string.IsNullOrEmpty(defines) ? defaultDefines : defines;
            return (str ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();
        }

        /// <summary>
        /// Gets completion items.
        /// </summary>
        /// <param name="code">Code text.</param>
        /// <param name="cursorPosition">Cursor position.</param>
        /// <param name="defines">Preprocessor symbols.</param>
        /// <param name="defaultUsing">Default using prefix.</param>
        /// <returns>Completion items.</returns>
        public List<CompletionItem> GetCompletions(string code, int cursorPosition, string defines, string defaultUsing)
        {
            lock (m_SyncLock)
            {
                ThrowIfDisposed();

                if (!m_IncludeCompilerPluginReferences
                    && (CodeRequestsCompilerPlugins(code) || CodeRequestsCompilerPlugins(defaultUsing)))
                {
                    m_IncludeCompilerPluginReferences = true;
                }

                var allDefineSymbols = ResolveDefineSymbols(defines, m_DefaultDefines, m_IgnoreRequestDefines);
                var parseOptions = new CSharpParseOptions(kind: SourceCodeKind.Script)
                    .WithPreprocessorSymbols(allDefineSymbols);

                var usingPrefix = BuildUsingPrefixLocked(defaultUsing);
                var fullCode = usingPrefix + (code ?? "");
                var adjustedPosition = usingPrefix.Length + cursorPosition;

                if (adjustedPosition < 0) adjustedPosition = 0;
                if (adjustedPosition > fullCode.Length) adjustedPosition = fullCode.Length;

                var tree = CSharpSyntaxTree.ParseText(fullCode, parseOptions);

                var prevCompilation = Volatile.Read(ref m_PreviousCompilation);
                var refs = GetReferencesLocked();
                using var seedScope = prevCompilation == null ? BorrowSessionSeedLocked() : null;
                CSharpCompilation compilation;
                if (seedScope != null)
                {
                    compilation = seedScope.Slot.ForkStatelessCompilation(tree, "CompletionTemp", ignoreAccessibility: true);
                }
                else
                {
                    var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                        .WithMetadataImportOptions(MetadataImportOptions.All)
                        .WithAllowUnsafe(true);
                    SetIgnoreAccessibility(options);

                    compilation = CSharpCompilation.CreateScriptCompilation(
                        "CompletionTemp",
                        tree,
                        refs,
                        options,
                        prevCompilation,
                        typeof(object));
                }

                var semanticModel = compilation.GetSemanticModel(tree);

                var root = tree.GetRoot();
                var token = root.FindToken(adjustedPosition);

                var memberAccess = token.Parent?.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
                var qualifiedName = token.Parent?.FirstAncestorOrSelf<QualifiedNameSyntax>();
                if (memberAccess == null && qualifiedName == null && adjustedPosition > 0)
                {
                    token = root.FindToken(adjustedPosition - 1);
                    memberAccess = token.Parent?.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
                    qualifiedName = token.Parent?.FirstAncestorOrSelf<QualifiedNameSyntax>();
                }

                while (memberAccess?.Parent is MemberAccessExpressionSyntax outer
                       && adjustedPosition > outer.OperatorToken.SpanStart)
                {
                    memberAccess = outer;
                }
                if (memberAccess != null && adjustedPosition > memberAccess.OperatorToken.SpanStart)
                {
                    var symbolInfo = semanticModel.GetSymbolInfo(memberAccess.Expression);

                    if (symbolInfo.Symbol is INamedTypeSymbol namedType)
                    {
                        var staticMembers = CollectAllTypeMembers(namedType)
                            .Where(m => m.IsStatic);
                        return BuildSortedCompletionItems(staticMembers);
                    }

                    if (symbolInfo.Symbol is INamespaceSymbol ns)
                    {
                        return BuildSortedCompletionItems(ns.GetMembers());
                    }

                    var typeInfo = semanticModel.GetTypeInfo(memberAccess.Expression);
                    var type = typeInfo.Type ?? typeInfo.ConvertedType;
                    if (type != null)
                    {
                        var lookupSymbols = semanticModel.LookupSymbols(adjustedPosition, type);
                        var allTypeMembers = CollectAllTypeMembers(type);
                        return BuildSortedCompletionItems(lookupSymbols.Concat(allTypeMembers));
                    }
                }

                // Qualified names appear outside expressions (e.g. "using UnityEngine." or type positions);
                // complete with members of the left namespace/type instead of falling back to scope lookup.
                while (qualifiedName?.Parent is QualifiedNameSyntax outerName
                       && adjustedPosition > outerName.DotToken.SpanStart)
                {
                    qualifiedName = outerName;
                }
                if (qualifiedName != null && adjustedPosition > qualifiedName.DotToken.SpanStart)
                {
                    var leftInfo = semanticModel.GetSymbolInfo(qualifiedName.Left);
                    if (leftInfo.Symbol is INamespaceOrTypeSymbol namespaceOrType)
                    {
                        return BuildSortedCompletionItems(namespaceOrType.GetMembers());
                    }
                }

                var symbols = semanticModel.LookupSymbols(adjustedPosition);
                return BuildSortedCompletionItems(symbols);
            }
        }

        private static IEnumerable<ISymbol> CollectAllTypeMembers(ITypeSymbol type)
        {
            var current = type;
            while (current != null)
            {
                foreach (var member in current.GetMembers())
                {
                    yield return member;
                }
                current = current.BaseType;
            }
        }

        private static List<CompletionItem> BuildSortedCompletionItems(IEnumerable<ISymbol> symbols)
        {
            return symbols
                .Where(s => s.CanBeReferencedByName && !IsObsolete(s))
                .GroupBy(s => s.Name)
                .Select(g => g.OrderBy(s => GetAccessibilityPriority(s.DeclaredAccessibility)).First())
                .OrderBy(s => GetAccessibilityPriority(s.DeclaredAccessibility))
                .ThenBy(s => GetKindPriority(s.Kind))
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Select(ToCompletionItem)
                .ToList();
        }

        private static int GetAccessibilityPriority(Accessibility accessibility)
        {
            switch (accessibility)
            {
                case Accessibility.Public: return 0;
                case Accessibility.Internal: return 1;
                case Accessibility.ProtectedOrInternal: return 1;
                case Accessibility.Protected: return 2;
                case Accessibility.ProtectedAndInternal: return 2;
                case Accessibility.Private: return 3;
                default: return 4;
            }
        }

        private static int GetKindPriority(SymbolKind kind)
        {
            switch (kind)
            {
                case SymbolKind.Local: return 0;
                case SymbolKind.Parameter: return 0;
                case SymbolKind.Field: return 1;
                case SymbolKind.Property: return 1;
                case SymbolKind.Method: return 2;
                case SymbolKind.Event: return 3;
                case SymbolKind.NamedType: return 4;
                case SymbolKind.Namespace: return 5;
                default: return 6;
            }
        }

        private static bool IsObsolete(ISymbol symbol)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                if (attr.AttributeClass != null
                    && attr.AttributeClass.Name == "ObsoleteAttribute"
                    && attr.AttributeClass.ContainingNamespace?.ToDisplayString() == "System")
                {
                    return true;
                }
            }
            return false;
        }

        private static CompletionItem ToCompletionItem(ISymbol symbol)
        {
            return new CompletionItem
            {
                Label = symbol.Name,
                Kind = symbol.Kind.ToString(),
                Detail = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                Accessibility = symbol.DeclaredAccessibility.ToString(),
            };
        }
    }
}
