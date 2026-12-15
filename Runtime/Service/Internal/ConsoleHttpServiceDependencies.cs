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
            Func<string, string> findRuntimeCompileSet,
            Func<string, CompilerBorrowScope> borrowEditorReplCompiler,
            Func<string, string, CompilerBorrowScope> borrowRuntimeReplCompiler)
        {
            EnvelopeFactory = envelopeFactory ?? throw new ArgumentNullException(nameof(envelopeFactory));
            BuildHealthResponseSnapshot = buildHealthResponseSnapshot ?? throw new ArgumentNullException(nameof(buildHealthResponseSnapshot));
            WriteEnvelopeResponseAsync = writeEnvelopeResponseAsync ?? throw new ArgumentNullException(nameof(writeEnvelopeResponseAsync));
            FindRuntimeCompileSet = findRuntimeCompileSet ?? throw new ArgumentNullException(nameof(findRuntimeCompileSet));
            BorrowEditorReplCompiler = borrowEditorReplCompiler ?? throw new ArgumentNullException(nameof(borrowEditorReplCompiler));
            BorrowRuntimeReplCompiler = borrowRuntimeReplCompiler ?? throw new ArgumentNullException(nameof(borrowRuntimeReplCompiler));
        }

        public HttpEnvelopeFactory EnvelopeFactory { get; }

        public Func<HealthResponse> BuildHealthResponseSnapshot { get; }

        public Func<HttpListenerContext, HttpResponseEnvelope, string, Task> WriteEnvelopeResponseAsync { get; }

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
