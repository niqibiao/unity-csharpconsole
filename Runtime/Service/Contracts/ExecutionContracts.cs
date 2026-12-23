using System;

namespace Zh1Zh1.CSharpConsole.Service
{
    [Serializable]
    internal class ExecuteREPLRequest
    {
        public string packageVersion;
        public string uuid = "";
        public bool reset;
        public bool ephemeral;
        public string dllBase64 = "";
        public string className = "";
        public string sessionGeneration = "";
        public int submissionId = -1;
    }

    [Serializable]
    internal class ForwardResetRequest
    {
        public string packageVersion;
        public string uuid = "";
        public bool reset;
    }
}
