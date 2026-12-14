using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Zh1Zh1.CSharpConsole.Interface;

namespace Zh1Zh1.CSharpConsole.Service.Internal
{
    internal sealed class ConsoleHttpServiceDependencies
    {
        public ConsoleHttpServiceDependencies(
            HttpEnvelopeFactory envelopeFactory,
            Func<HealthResponse> buildHealthResponseSnapshot,
            Func<HttpListenerContext, HttpResponseEnvelope, string, Task> writeEnvelopeResponseAsync,
            Func<string, IREPLCompiler> fetchEditorReplCompiler,
            Func<string, string, IREPLCompiler> fetchRuntimeReplCompiler,
            Func<string, string> findRuntimeCompileSet,
            Func<string, CompilerBorrowScope> borrowEditorReplCompiler = null,
            Func<string, string, CompilerBorrowScope> borrowRuntimeReplCompiler = null)
        {
            EnvelopeFactory = envelopeFactory;
            BuildHealthResponseSnapshot = buildHealthResponseSnapshot;
            WriteEnvelopeResponseAsync = writeEnvelopeResponseAsync;
            FetchEditorReplCompiler = fetchEditorReplCompiler;
            FetchRuntimeReplCompiler = fetchRuntimeReplCompiler;
            FindRuntimeCompileSet = findRuntimeCompileSet;
            BorrowEditorReplCompiler = borrowEditorReplCompiler;
            BorrowRuntimeReplCompiler = borrowRuntimeReplCompiler;
        }

        public HttpEnvelopeFactory EnvelopeFactory { get; }

        public Func<HealthResponse> BuildHealthResponseSnapshot { get; }

        public Func<HttpListenerContext, HttpResponseEnvelope, string, Task> WriteEnvelopeResponseAsync { get; }

        public Func<string, IREPLCompiler> FetchEditorReplCompiler { get; }

        public Func<string, string, IREPLCompiler> FetchRuntimeReplCompiler { get; }

        public Func<string, string> FindRuntimeCompileSet { get; }

        public Func<string, CompilerBorrowScope> BorrowEditorReplCompiler { get; }

        public Func<string, string, CompilerBorrowScope> BorrowRuntimeReplCompiler { get; }

        public static async Task<string> ReadRequestBodyAsync(HttpListenerContext context)
        {
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            return await reader.ReadToEndAsync();
        }
    }
}
