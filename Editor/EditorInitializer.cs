using System;
using Zh1Zh1.CSharpConsole.Editor.Compiler;
using Zh1Zh1.CSharpConsole.Executor;
using Zh1Zh1.CSharpConsole.Service;
using UnityEditor;

namespace Zh1Zh1.CSharpConsole.Editor
{
    public static class EditorInitializer
    {
        private readonly static bool s_IsWorkerProcess = AssetDatabase.IsAssetImportWorkerProcess();

        [InitializeOnLoadMethod]
        private static void CSharpConsoleInitialize()
        {
            if (s_IsWorkerProcess)
            {
                return;
            }

            ConsoleHttpService.Shutdown();
            var defaultDefines = EditorREPLCompiler.ResolveDefaultDefines();
            ConsoleHttpService.InitializeForEditor(
                () => new EditorREPLCompiler(defaultDefines),
                () => new REPLExecutor(),
                runtimeDllPath => new RuntimeREPLCompiler(runtimeDllPath),
                onClearSessionCaches: () =>
                {
                    StatelessSeedCache.ClearAll();
                    SharedMetadataReferenceCache.ClearAndRetireAll();
                },
                statelessEditorCompiler: (code, defines, defaultUsing) =>
                    EditorREPLCompiler.CompileStateless(code, defines, defaultUsing, defaultDefines),
                statelessRuntimeCompiler: (runtimeDllPath, code, defines, defaultUsing) =>
                    RuntimeREPLCompiler.CompileStateless(runtimeDllPath, code, defines, defaultUsing));
            ConsoleLog.Info("CSharpConsole initialize finished");
        }

        [InitializeOnLoadMethod]
        private static void RegisterEditorCallbacks()
        {
            if (s_IsWorkerProcess)
            {
                return;
            }

            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.quitting -= ConsoleHttpService.Shutdown;
            EditorApplication.quitting += ConsoleHttpService.Shutdown;
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
            ConsoleHttpService.RegisterRefreshLifecycleCallbacks();
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            var loaded = args?.LoadedAssembly;
            if (loaded != null && !loaded.IsDynamic && !string.IsNullOrEmpty(loaded.Location))
            {
                SharedMetadataReferenceCache.NotifyExternalChange();
            }
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            switch (state)
            {
                case PlayModeStateChange.ExitingEditMode:
                case PlayModeStateChange.ExitingPlayMode:
                    CSharpConsoleInitialize();
                    break;
            }
        }
    }
}
