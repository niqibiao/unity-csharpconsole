namespace Zh1Zh1.CSharpConsole.Service
{
    public static class ConsoleServiceConfig
    {
        public const string PackageVersion = "2.6.0";
        public const int ProtocolVersion = 1;

        internal static string VersionError(string peerVersion)
        {
            if (System.Version.TryParse(peerVersion, out var peer) && peer.Build >= 0 && peer.Revision < 0)
            {
                var local = new System.Version(PackageVersion);
                if (peer.Major == local.Major && peer.Minor == local.Minor)
                {
                    return null;
                }
            }

            var actual = string.IsNullOrWhiteSpace(peerVersion) ? "missing" : peerVersion;
            return $"Package version mismatch (local {PackageVersion}, peer {actual}). Upgrade the CLI and Editor package and rebuild the Player on the same major.minor line.";
        }

        public static int MainThreadTimeoutMs { get; set; } = 30_000;

        /// <summary>
        /// Must be set before ConsoleHttpService is first used. The HttpClient
        /// timeout is captured once at static initialization.
        /// </summary>
        public static int HttpClientTimeoutMs { get; set; } = 30_000;

        /// <summary>
        /// Idle timeout in seconds before stateful REPL compiler/executor sessions are evicted.
        /// Defaults to 6 hours (21600s).
        /// </summary>
        public static double SessionIdleTimeoutSeconds { get; set; } = 21600.0;

        /// <summary>
        /// Maximum number of stateful REPL sessions retained concurrently before LRU eviction.
        /// </summary>
        public static int MaxRetainedSessions { get; set; } = 1024;
    }
}
