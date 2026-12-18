using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace TodoAgent.Analyzers
{
    /// <summary>
    /// Custom Roslyn Analyzer enforcing TodoAgent production reliability invariants at compile time:
    /// - TDA001: Prohibits sync-over-async blocking (.GetAwaiter().GetResult(), Task.Wait(), Task&lt;T&gt;.Result).
    /// - TDA002: Prohibits async void methods outside UI code-behind (*.axaml.cs) event handlers.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class ProductionSafetyAnalyzer : DiagnosticAnalyzer
    {
        public const string SyncOverAsyncRuleId = "TDA001";
        public const string AsyncVoidRuleId = "TDA002";

        private static readonly DiagnosticDescriptor SyncOverAsyncRule = new DiagnosticDescriptor(
            id: SyncOverAsyncRuleId,
            title: "Avoid sync-over-async blocking calls",
            messageFormat: "Do not call '{0}' synchronously on a Task; await asynchronously to prevent deadlocks and thread-pool starvation",
            category: "Reliability",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Blocking synchronously on asynchronous operations risks SynchronizationContext deadlocks and thread-pool starvation.");

        private static readonly DiagnosticDescriptor AsyncVoidRule = new DiagnosticDescriptor(
            id: AsyncVoidRuleId,
            title: "Avoid async void methods outside UI event handlers",
            messageFormat: "Method '{0}' is 'async void'; return Task instead so exceptions are observable and cannot crash the process",
            category: "Reliability",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Unhandled exceptions in async void methods terminate the process.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(SyncOverAsyncRule, AsyncVoidRule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
            context.RegisterSyntaxNodeAction(AnalyzeMemberAccess, SyntaxKind.SimpleMemberAccessExpression);
            context.RegisterSyntaxNodeAction(AnalyzeMethodDeclaration, SyntaxKind.MethodDeclaration);
        }

        private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
        {
            var invocation = (InvocationExpressionSyntax)context.Node;
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                return;
            }

            var methodName = memberAccess.Name.Identifier.ValueText;
            if (methodName != "GetResult" && methodName != "Wait")
            {
                return;
            }

            var symbol = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (symbol is null)
            {
                return;
            }

            var containingType = symbol.ContainingType?.ToDisplayString() ?? string.Empty;
            if (methodName == "GetResult"
                && (containingType.StartsWith("System.Runtime.CompilerServices.TaskAwaiter", StringComparison.Ordinal)
                    || containingType.StartsWith("System.Runtime.CompilerServices.ValueTaskAwaiter", StringComparison.Ordinal)
                    || containingType.StartsWith("System.Runtime.CompilerServices.ConfiguredTaskAwaitable", StringComparison.Ordinal)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    SyncOverAsyncRule,
                    invocation.GetLocation(),
                    "GetAwaiter().GetResult()"));
            }
            else if (methodName == "Wait"
                && (containingType == "System.Threading.Tasks.Task"
                    || containingType.StartsWith("System.Threading.Tasks.Task<", StringComparison.Ordinal)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    SyncOverAsyncRule,
                    invocation.GetLocation(),
                    "Task.Wait()"));
            }
        }

        private static void AnalyzeMemberAccess(SyntaxNodeAnalysisContext context)
        {
            var memberAccess = (MemberAccessExpressionSyntax)context.Node;
            if (memberAccess.Name.Identifier.ValueText != "Result")
            {
                return;
            }

            var symbol = context.SemanticModel.GetSymbolInfo(memberAccess, context.CancellationToken).Symbol as IPropertySymbol;
            if (symbol is null)
            {
                return;
            }

            var containingType = symbol.ContainingType?.ToDisplayString() ?? string.Empty;
            if (containingType.StartsWith("System.Threading.Tasks.Task<", StringComparison.Ordinal)
                || containingType.StartsWith("System.Threading.Tasks.ValueTask<", StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    SyncOverAsyncRule,
                    memberAccess.Name.GetLocation(),
                    "Task<T>.Result"));
            }
        }

        private static void AnalyzeMethodDeclaration(SyntaxNodeAnalysisContext context)
        {
            var method = (MethodDeclarationSyntax)context.Node;
            if (!method.Modifiers.Any(SyntaxKind.AsyncKeyword))
            {
                return;
            }

            if (method.ReturnType is not PredefinedTypeSyntax predefined
                || !predefined.Keyword.IsKind(SyntaxKind.VoidKeyword))
            {
                return;
            }

            // Allow guarded UI event handlers strictly inside Avalonia code-behind (*.axaml.cs).
            var filePath = method.SyntaxTree.FilePath ?? string.Empty;
            if (filePath.EndsWith(".axaml.cs", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                AsyncVoidRule,
                method.Identifier.GetLocation(),
                method.Identifier.ValueText));
        }
    }
}
