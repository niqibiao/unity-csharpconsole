using System;
using System.Globalization;
using System.Reflection;
using System.Threading.Tasks;
using Zh1Zh1.CSharpConsole.Interface;

namespace Zh1Zh1.CSharpConsole.Executor
{
    /// <summary>
    /// Provides shared DLL loading and execution logic with lazy submission-slot growth
    /// and deterministic closure reference cleanup for Editor and HybridCLR/IL2CPP Players.
    /// </summary>
    public class REPLExecutor : IREPLExecutor, IDisposable
    {
        public const int INITIAL_SUBMISSION_CAPACITY = 8;
        public const int MAX_SUBMISSION_CAPACITY = REPLExecutorLimits.MAX_SUBMISSION_ID + 1;

        private readonly object m_SyncLock = new object();
        private object[] m_SubmissionArray = new object[INITIAL_SUBMISSION_CAPACITY];
        private int m_FallbackSubmissionId;
        private int m_ActiveExecutions;
        private bool m_Disposed;

        internal int CurrentSubmissionCapacity
        {
            get
            {
                lock (m_SyncLock)
                {
                    return m_SubmissionArray != null ? m_SubmissionArray.Length : 0;
                }
            }
        }

        public Task<object> ExecuteAsync(byte[] assemblyBytes, string scriptClassName)
        {
            object[] submissionStates;
            lock (m_SyncLock)
            {
                if (m_Disposed)
                {
                    throw new ObjectDisposedException(nameof(REPLExecutor));
                }

                submissionStates = (assemblyBytes != null && assemblyBytes.Length > 0 && !string.IsNullOrEmpty(scriptClassName))
                    ? EnsureSubmissionCapacityLocked(scriptClassName)
                    : m_SubmissionArray;
                m_ActiveExecutions++;
            }

            return ExecuteAndTrackAsync(assemblyBytes, scriptClassName, submissionStates);
        }

        public void Dispose()
        {
            lock (m_SyncLock)
            {
                if (m_Disposed)
                {
                    return;
                }

                m_Disposed = true;
                if (m_ActiveExecutions == 0 && m_SubmissionArray != null)
                {
                    Array.Clear(m_SubmissionArray, 0, m_SubmissionArray.Length);
                    m_SubmissionArray = null;
                }
            }
        }

        private async Task<object> ExecuteAndTrackAsync(byte[] assemblyBytes, string scriptClassName, object[] submissionStates)
        {
            try
            {
                return await ExecuteCoreAsync(assemblyBytes, scriptClassName, submissionStates);
            }
            finally
            {
                lock (m_SyncLock)
                {
                    m_ActiveExecutions--;
                    if (m_Disposed && m_ActiveExecutions == 0 && m_SubmissionArray != null)
                    {
                        Array.Clear(m_SubmissionArray, 0, m_SubmissionArray.Length);
                        m_SubmissionArray = null;
                    }
                }
            }
        }

        /// <summary>
        /// Executes a single stateless (<c>ephemeral = true</c>) script assembly without allocating
        /// a persistent session array or retaining submission closures after return.
        /// Roslyn reserves <c>submissionStates[0]</c> for the host globals object and writes
        /// Submission#0 into <c>submissionStates[1]</c>, so a 2-element array is required.
        /// </summary>
        public static Task<object> ExecuteEphemeralAsync(byte[] assemblyBytes, string scriptClassName)
        {
            var transientSubmissionStates = new object[2];
            return ExecuteCoreAsync(assemblyBytes, scriptClassName, transientSubmissionStates);
        }

        private object[] EnsureSubmissionCapacityLocked(string scriptClassName)
        {
            int submissionId;
            if (TryParseTrailingSubmissionId(scriptClassName, out var parsedSubmissionId))
            {
                submissionId = parsedSubmissionId;
                if (parsedSubmissionId >= m_FallbackSubmissionId)
                {
                    m_FallbackSubmissionId = parsedSubmissionId + 1;
                }
            }
            else
            {
                submissionId = m_FallbackSubmissionId;
                if (m_FallbackSubmissionId < REPLExecutorLimits.MAX_SUBMISSION_ID)
                {
                    m_FallbackSubmissionId++;
                }
            }

            // Roslyn reserves slot 0 for globals and writes Submission#{submissionId} into slot (submissionId + 1).
            var requiredSlot = submissionId + 1;
            var requiredLength = requiredSlot >= MAX_SUBMISSION_CAPACITY
                ? MAX_SUBMISSION_CAPACITY
                : Math.Max(2, requiredSlot + 1);

            if (m_SubmissionArray.Length < requiredLength)
            {
                var nextCapacity = m_SubmissionArray.Length;
                while (nextCapacity < requiredLength && nextCapacity < MAX_SUBMISSION_CAPACITY)
                {
                    nextCapacity = nextCapacity > (MAX_SUBMISSION_CAPACITY / 2)
                        ? MAX_SUBMISSION_CAPACITY
                        : nextCapacity * 2;
                }

                if (nextCapacity > MAX_SUBMISSION_CAPACITY)
                {
                    nextCapacity = MAX_SUBMISSION_CAPACITY;
                }

                Array.Resize(ref m_SubmissionArray, nextCapacity);
            }

            return m_SubmissionArray;
        }

        internal bool HasStateForSubmission(int submissionId)
        {
            lock (m_SyncLock)
            {
                var slotIndex = submissionId + 1;
                return !m_Disposed
                    && submissionId >= 0
                    && m_SubmissionArray != null
                    && slotIndex < m_SubmissionArray.Length
                    && m_SubmissionArray[slotIndex] != null;
            }
        }

        internal bool HasPriorStateFor(int submissionId)
        {
            lock (m_SyncLock)
            {
                if (m_Disposed || m_SubmissionArray == null)
                {
                    return false;
                }

                if (submissionId <= 0)
                {
                    return true;
                }

                if (submissionId >= m_SubmissionArray.Length)
                {
                    return false;
                }

                for (var i = 1; i <= submissionId; i++)
                {
                    if (m_SubmissionArray[i] == null)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        internal static bool TryParseTrailingSubmissionId(string scriptClassName, out int submissionId)
        {
            submissionId = -1;
            if (string.IsNullOrEmpty(scriptClassName))
            {
                return false;
            }

            var underscoreIndex = scriptClassName.LastIndexOf('_');
            if (underscoreIndex < 0 || underscoreIndex >= scriptClassName.Length - 1)
            {
                return false;
            }

            var suffix = scriptClassName.Substring(underscoreIndex + 1);
            if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                return false;
            }

            submissionId = parsed;
            return true;
        }

        private static async Task<object> ExecuteCoreAsync(byte[] assemblyBytes, string scriptClassName, object[] submissionStates)
        {
            if (assemblyBytes == null || assemblyBytes.Length == 0)
            {
                return "DLL bytes is null or empty";
            }

            if (string.IsNullOrEmpty(scriptClassName))
            {
                return "Script class name is null or empty";
            }

            try
            {
                var assembly = Assembly.Load(assemblyBytes);

                var scriptType = assembly.GetType(scriptClassName);
                if (scriptType == null)
                {
                    return $"Cannot find script type: {scriptClassName}";
                }

                var factory = scriptType.GetMethod("<Factory>", BindingFlags.Public | BindingFlags.Static);
                if (factory == null)
                {
                    return $"Cannot find <Factory> method in {scriptClassName}";
                }

                var task = (Task<object>)factory.Invoke(null, new object[] { submissionStates });
                return await task;
            }
            catch (TargetInvocationException ex)
            {
                var inner = ex.InnerException;
                ConsoleLog.Warning($"Execution error: {inner?.Message}\n{inner?.StackTrace}");
                return ConsoleLog.Format($"Execution error: {inner?.Message}");
            }
            catch (Exception ex)
            {
                ConsoleLog.Warning($"Load error: {ex.Message}\n{ex.StackTrace}");
                return ConsoleLog.Format($"Load error: {ex.Message}");
            }
        }
    }
}
