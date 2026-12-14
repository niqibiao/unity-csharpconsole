using System;
using System.Reflection;
using System.Threading.Tasks;
using Zh1Zh1.CSharpConsole.Interface;

namespace Zh1Zh1.CSharpConsole.Executor
{
    /// <summary>
    /// Provides shared DLL loading and execution logic.
    /// </summary>
    public class REPLExecutor : IREPLExecutor
    {
        private readonly object[] m_SubmissionArray = new object[REPLExecutorLimits.MAX_SUBMISSION_ID + 1];

        public Task<object> ExecuteAsync(byte[] assemblyBytes, string scriptClassName)
        {
            return ExecuteCoreAsync(assemblyBytes, scriptClassName, m_SubmissionArray);
        }

        /// <summary>
        /// Executes a single stateless (<c>ephemeral = true</c>) script assembly without allocating
        /// a persistent 4097-slot session array or retaining submission closures after return.
        /// Roslyn reserves <c>submissionStates[0]</c> for the host globals object and writes
        /// Submission#0 into <c>submissionStates[1]</c>, so a 2-element array is required.
        /// </summary>
        public static Task<object> ExecuteEphemeralAsync(byte[] assemblyBytes, string scriptClassName)
        {
            var transientSubmissionStates = new object[2];
            return ExecuteCoreAsync(assemblyBytes, scriptClassName, transientSubmissionStates);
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
