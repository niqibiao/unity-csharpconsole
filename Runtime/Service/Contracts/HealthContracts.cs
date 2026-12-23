using System;

namespace Zh1Zh1.CSharpConsole.Service
{
    internal enum RefreshPhase
    {
        None,
        Requested,
        RefreshingAssets,
        Compiling,
        Reloading,
        Ready,
        Failed
    }

    [Serializable]
    internal class RefreshOperationState
    {
        public string opId = "";
        public string requestedAtUtc = "";
        public string action = "";
        public string phase = "";
        public bool compileRequested;
        public bool reloadObserved;
        public int generation;
        public int effectivePort;
        public string message = "";

        [NonSerialized]
        private RefreshPhase _phaseValue;

        public RefreshPhase PhaseValue
        {
            get => _phaseValue;
            set
            {
                _phaseValue = value;
                phase = ConsoleHttpService.PhaseToString(value);
            }
        }

        public void SyncPhaseFromSerialized()
        {
            _phaseValue = ConsoleHttpService.ParsePhase(phase);
            phase = ConsoleHttpService.PhaseToString(_phaseValue);
        }
    }

    [Serializable]
    internal class HealthResponse
    {
        public bool ok;
        public bool initialized;
        public bool isEditor;
        public int port;
        public bool refreshing;
        public int generation;
        public string editorState = "";
        public string packageVersion = "";
        public int protocolVersion;
        public string unityVersion = "";

        /// <summary>
        /// The build this player came from, empty in the editor and in players built
        /// before the package reported it. Lets the compiling editor tell whether the
        /// material it is about to compile against describes this player -- see
        /// ConsoleBuildIdentity.
        /// </summary>
        public string buildGuid = "";

        public bool isCompiling;
        public bool compileFailed;
        public bool isUpdating;
        public bool isPlaying;
        public int mainThreadHeartbeatAgeMs;
        public string scriptChangesWhilePlaying = "";
        public RefreshOperationState operation = new RefreshOperationState();
    }

    [Serializable]
    internal class RefreshRequest
    {
        public string packageVersion;
        public bool exitPlayModeIfNeeded;
        public string[] changedFiles;
    }

    [Serializable]
    internal class RefreshResponse
    {
        public bool ok;
        public bool accepted;
        public bool sessionsCleared;
        public bool refreshing;
        public bool exitPlayModeRequested;
        public int generation;
        public string message = "";
        public RefreshOperationState operation = new RefreshOperationState();
    }
}
