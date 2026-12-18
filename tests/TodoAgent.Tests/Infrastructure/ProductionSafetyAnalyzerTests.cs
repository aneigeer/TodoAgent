using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using TodoAgent.Analyzers;

namespace TodoAgent.Tests.Infrastructure;

public sealed class ProductionSafetyAnalyzerTests
{
    [Fact]
    public async Task FlagsBlockingCallsAndAsyncVoidDelegatesWithoutFlaggingGuardedUi()
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            class View {
              void Sync() {
                Task.WaitAll(Task.CompletedTask);
                Task.WaitAny(Task.CompletedTask);
                Thread.Sleep(1);
                new SemaphoreSlim(1).Wait();
                Task.CompletedTask.Wait();
                Task.CompletedTask.GetAwaiter().GetResult();
                _ = Task.FromResult(1).Result;
              }
              Action Callback = async () => await Task.Yield();
              Func<Task> Safe = async () => await Task.Yield();
              async void Bad(object sender, EventArgs args) { await Task.Yield(); }
              async void Good(object sender, EventArgs args) {
                try { await Task.Yield(); }
                catch (Exception) {}
              }
            }
            """;
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var references = paths.Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("AnalyzerFixture",
            [CSharpSyntaxTree.ParseText(source, path: "View.axaml.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var diagnostics = await compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new ProductionSafetyAnalyzer())).GetAnalyzerDiagnosticsAsync();
        Assert.Equal(7, diagnostics.Count(item => item.Id == "TDA001"));
        Assert.Equal(2, diagnostics.Count(item => item.Id == "TDA002"));
    }
}
