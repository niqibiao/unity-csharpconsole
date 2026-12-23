using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;

namespace Zh1Zh1.CSharpConsole.Service.Internal
{
    internal sealed class ConsoleHttpServiceDependencies
    {
        public ConsoleHttpServiceDependencies(
            HttpEnvelopeFactory envelopeFactory,
            Func<HealthResponse> buildHealthResponseSnapshot,
            Func<HttpListenerContext, HttpResponseEnvelope, string, Task> writeEnvelopeResponseAsync,
            Func<string, CompilerBorrowScope> borrowEditorReplCompiler,
            Func<string, string, CompilerBorrowScope> borrowRuntimeReplCompiler,
            Func<string, string> findRuntimeCompileSet)
        {
            EnvelopeFactory = envelopeFactory;
            BuildHealthResponseSnapshot = buildHealthResponseSnapshot;
            WriteEnvelopeResponseAsync = writeEnvelopeResponseAsync;
            BorrowEditorReplCompiler = borrowEditorReplCompiler;
            BorrowRuntimeReplCompiler = borrowRuntimeReplCompiler;
            FindRuntimeCompileSet = findRuntimeCompileSet;
        }

        public HttpEnvelopeFactory EnvelopeFactory { get; }

        public Func<HealthResponse> BuildHealthResponseSnapshot { get; }

        public Func<HttpListenerContext, HttpResponseEnvelope, string, Task> WriteEnvelopeResponseAsync { get; }

        public Func<string, CompilerBorrowScope> BorrowEditorReplCompiler { get; }

        public Func<string, string, CompilerBorrowScope> BorrowRuntimeReplCompiler { get; }

        public Func<string, string> FindRuntimeCompileSet { get; }

        public static async Task<string> ReadRequestBodyAsync(HttpListenerContext context)
        {
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            return await reader.ReadToEndAsync();
        }
    }
}
