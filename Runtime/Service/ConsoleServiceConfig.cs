namespace Zh1Zh1.CSharpConsole.Service
{
    public static class ConsoleServiceConfig
    {
        public const string PackageVersion = "2.5.1";
        public const int ProtocolVersion = 1;

        public static int MainThreadTimeoutMs { get; set; } = 30_000;

        /// <summary>
        /// Must be set before ConsoleHttpService is first used. The HttpClient
        /// timeout is captured once at static initialization.
        /// </summary>
        public static int HttpClientTimeoutMs { get; set; } = 30_000;

        /// <summary>
        /// Idle timeout in seconds before stateful REPL compiler/executor sessions are evicted.
        /// Defaults to 30 minutes (1800s).
        /// </summary>
        public static double SessionIdleTimeoutSeconds { get; set; } = 1800.0;

        /// <summary>
        /// Maximum number of stateful REPL sessions retained concurrently before LRU eviction.
        /// </summary>
        public static int MaxRetainedSessions { get; set; } = 32;
    }
}
