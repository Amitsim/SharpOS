using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SharpOS.TestKit.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestKitAnalyzer : DiagnosticAnalyzer
{
    private static DiagnosticDescriptor D(string id, string title, string message) =>
        new(id, title, message, "TestKit", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor TK001 = D("TK001", "Test container must be a top-level partial type", "'{0}' must be a top-level partial type");
    private static readonly DiagnosticDescriptor TK002 = D("TK002", "Test container must be a static class or an unmanaged struct", "'{0}' must be a static class or an unmanaged struct (fixtures live in runner-owned memory)");
    private static readonly DiagnosticDescriptor TK003 = D("TK003", "Invalid test method signature", "Test method '{0}' must return void and not be async; [Fact]/[OomSweep] methods take no parameters");
    private static readonly DiagnosticDescriptor TK004 = D("TK004", "try/catch/throw are not supported in tests", "There are no exceptions in SharpOS: use Assert.Status, Expect.* or [ExpectKill]");
    private static readonly DiagnosticDescriptor TK005 = D("TK005", "Assert inside a lock scope", "Assert aborts the test thread: calling it inside a lock scope leaks the lock. Use Expect.* or end the scope first");
    private static readonly DiagnosticDescriptor TK007 = D("TK007", "InlineData does not match the test parameters", "InlineData has {0} value(s) but '{1}' has {2} parameter(s)");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(TK001, TK002, TK003, TK004, TK005, TK007);

    public override void Initialize(AnalysisContext ctx)
    {
        ctx.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        ctx.EnableConcurrentExecution();
        ctx.RegisterSymbolAction(AnalyzeMethod, SymbolKind.Method);
        ctx.RegisterSyntaxNodeAction(AnalyzeTry, SyntaxKind.TryStatement, SyntaxKind.ThrowStatement, SyntaxKind.ThrowExpression);
        ctx.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static bool IsTest(IMethodSymbol m, out bool theory)
    {
        theory = false;
        bool any = false;
        foreach (AttributeData a in m.GetAttributes())
        {
            switch (a.AttributeClass?.ToDisplayString())
            {
                case "SharpOS.TestKit.FactAttribute":
                case "SharpOS.TestKit.OomSweepAttribute": any = true; break;
                case "SharpOS.TestKit.TheoryAttribute": any = true; theory = true; break;
            }
        }
        return any;
    }

    private static bool IsPartial(SyntaxReference r) =>
        r.GetSyntax() is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword);

    private static void AnalyzeMethod(SymbolAnalysisContext ctx)
    {
        var m = (IMethodSymbol)ctx.Symbol;
        if (!IsTest(m, out bool theory)) return;

        Location loc = m.Locations[0];
        INamedTypeSymbol t = m.ContainingType;

        if (t.ContainingType != null || !t.DeclaringSyntaxReferences.All(IsPartial))
            ctx.ReportDiagnostic(Diagnostic.Create(TK001, loc, t.Name));
        if (!t.IsStatic && !(t.TypeKind == TypeKind.Struct && t.IsUnmanagedType))
            ctx.ReportDiagnostic(Diagnostic.Create(TK002, loc, t.Name));
        if (!m.ReturnsVoid || m.IsAsync || (!theory && m.Parameters.Length != 0))
            ctx.ReportDiagnostic(Diagnostic.Create(TK003, loc, m.Name));

        if (!theory) return;
        foreach (AttributeData a in m.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() != "SharpOS.TestKit.InlineDataAttribute") continue;
            int count = a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Kind == TypedConstantKind.Array
                ? (a.ConstructorArguments[0].IsNull ? 0 : a.ConstructorArguments[0].Values.Length)
                : a.ConstructorArguments.Length;
            if (count != m.Parameters.Length)
                ctx.ReportDiagnostic(Diagnostic.Create(TK007, a.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? loc,
                    count, m.Name, m.Parameters.Length));
        }
    }

    private static void AnalyzeTry(SyntaxNodeAnalysisContext ctx)
    {
        if (ctx.ContainingSymbol is IMethodSymbol m && IsTest(m, out _))
            ctx.ReportDiagnostic(Diagnostic.Create(TK004, ctx.Node.GetLocation()));
    }

    private static void AnalyzeInvocation(OperationAnalysisContext ctx)
    {
        var inv = (IInvocationOperation)ctx.Operation;
        if (inv.TargetMethod.ContainingType.ToDisplayString() != "SharpOS.TestKit.Assert") return;

        for (IOperation? p = inv.Parent; p != null; p = p.Parent)
        {
            if (p is not IUsingOperation u) continue;
            ITypeSymbol? type = u.Resources is IVariableDeclarationGroupOperation g
                ? g.Declarations.FirstOrDefault()?.Declarators.FirstOrDefault()?.Symbol.Type
                : u.Resources.Type;
            if (type != null && (type.Name == "SpinLockScope" || type.Name == "MutexScope"))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(TK005, inv.Syntax.GetLocation()));
                return;
            }
        }
    }
}
