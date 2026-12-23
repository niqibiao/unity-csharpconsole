using UnityEngine;
using UnityEngine.Scripting;
using Zh1Zh1.CSharpConsole.Executor;
using Zh1Zh1.CSharpConsole.Service;

#if !UNITY_EDITOR && !ZH1ZH1_CSC_DISABLE_AUTOSTART
// The service starts from RuntimeInitializeOnLoadMethod, so no project code has to
// reference this assembly; the linker drops an unreferenced assembly unless it is marked.
[assembly: AlwaysLinkAssembly]
#endif

namespace Zh1Zh1.CSharpConsole
{
    public static class RuntimeInitializer
    {
        /// <summary>
        /// Starts the service in a development Player; call it on the main thread.
        /// On Unity 6000.0.31f1+ and 6000.1+, the service starts automatically after
        /// the first scene loads unless <c>ZH1ZH1_CSC_DISABLE_AUTOSTART</c> is defined.
        /// On Unity 2022.3.x, 2023.x, and 6000.0.0f1-6000.0.30f1 (Unity UUM-85476),
        /// call this method explicitly under <c>#if DEVELOPMENT_BUILD</c> (for example
        /// from <c>MonoBehaviour.Awake</c>). Repeated calls reuse the service.
        /// </summary>
#if !UNITY_EDITOR && !ZH1ZH1_CSC_DISABLE_AUTOSTART
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
#endif
        public static void ConsoleInitialize()
        {
            // Before the service starts: it answers on a worker thread, and the build
            // GUID may only be read from this one.
            ConsoleBuildIdentity.Capture();
            ConsoleHttpService.InitializeForRuntime(() => new REPLExecutor());
        }
    }
}
