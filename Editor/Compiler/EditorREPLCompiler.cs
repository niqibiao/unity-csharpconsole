using System.Linq;
using System.Threading;
using UnityEditor.Compilation;

namespace Zh1Zh1.CSharpConsole.Editor.Compiler
{
    public class EditorREPLCompiler : BaseREPLCompiler
    {
        private static string s_CachedDefaultDefines = string.Empty;

        public EditorREPLCompiler(string defaultDefines = null)
            : base("EditorScript_", defaultDefines ?? Volatile.Read(ref s_CachedDefaultDefines) ?? "", cacheReferences: true)
        {
        }

        public static (byte[] assemblyBytes, string scriptClass, string errorMsg, string notice) CompileStateless(
            string code,
            string defines = null,
            string defaultUsing = null,
            string fallbackDefaultDefines = null)
        {
            var effectiveDefaultDefines = fallbackDefaultDefines ?? Volatile.Read(ref s_CachedDefaultDefines) ?? string.Empty;
            return CompileStatelessCore(
                code,
                defines,
                defaultUsing,
                defaultDefines: effectiveDefaultDefines,
                runtimeDllPath: null,
                ignoreRequestDefines: false,
                useOnlyRuntimeReferences: false);
        }

        // Must be called on the main thread — GetDefinesFromAssemblyName
        // internally requires EditorUserBuildSettings.activeBuildTarget.
        internal static string ResolveDefaultDefines()
        {
            var assemblyName = typeof(EditorREPLCompiler).Assembly.GetName().Name;
            var defines = CompilationPipeline.GetDefinesFromAssemblyName(assemblyName);
            if (defines == null || defines.Length == 0)
            {
                ConsoleLog.Warning($"Unable to resolve scripting defines for assembly '{assemblyName}'. Falling back to empty define set.");
                Volatile.Write(ref s_CachedDefaultDefines, string.Empty);
                return string.Empty;
            }

            var resolved = string.Join(";", defines.Where(symbol => !string.IsNullOrWhiteSpace(symbol)).Distinct());
            Volatile.Write(ref s_CachedDefaultDefines, resolved);
            return resolved;
        }
    }
}
