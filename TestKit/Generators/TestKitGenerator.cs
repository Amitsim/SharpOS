using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpOS.TestKit.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class TestKitGenerator : IIncrementalGenerator
{
    private const string Ns = "SharpOS.TestKit.";
    private enum Kind { Fact, Theory, Oom }

    private const uint FOom = 1, FOomPersistent = 2, FNoLeak = 4, FExpectKill = 8;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<ImmutableArray<EquatableArray<CaseModel>>> Provider(string attribute, Kind kind) =>
            context.SyntaxProvider.ForAttributeWithMetadataName(
                Ns + attribute,
                static (node, _) => node is MethodDeclarationSyntax,
                (ctx, _) => Extract(ctx, kind)).Collect();

        var target = context.AnalyzerConfigOptionsProvider.Select(static (o, _) =>
            o.GlobalOptions.TryGetValue("build_property.TestKitTarget", out var v) ? v : "Kernel");

        var all = Provider("FactAttribute", Kind.Fact)
            .Combine(Provider("TheoryAttribute", Kind.Theory))
            .Combine(Provider("OomSweepAttribute", Kind.Oom))
            .Combine(target);

        context.RegisterSourceOutput(all, static (spc, t) =>
        {
            var cases = new List<CaseModel>();
            foreach (var a in t.Left.Left.Left) cases.AddRange(a);
            foreach (var a in t.Left.Left.Right) cases.AddRange(a);
            foreach (var a in t.Left.Right) cases.AddRange(a);
            Emit(spc, cases, t.Right);
        });
    }

    private static EquatableArray<CaseModel> Extract(GeneratorAttributeSyntaxContext c, Kind kind)
    {
        if (c.TargetSymbol is not IMethodSymbol m) return default;
        INamedTypeSymbol t = m.ContainingType;
        if (t.ContainingType != null || t.IsGenericType || m.IsGenericMethod || !m.ReturnsVoid) return default;
        if (kind != Kind.Theory && m.Parameters.Length != 0) return default;

        bool partial = t.DeclaringSyntaxReferences.All(r =>
            r.GetSyntax() is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword));
        string ns = t.ContainingNamespace.IsGlobalNamespace ? "" : t.ContainingNamespace.ToDisplayString();
        bool hasDispose = t.GetMembers("Dispose").OfType<IMethodSymbol>().Any(x => !x.IsStatic && x.Parameters.Length == 0);

        uint flags = kind == Kind.Oom ? FOom : 0, timeout = 0, minCpus = 0, reqClass = 0;
        string? skip = null;
        var traits = new List<string>();

        AttributeData main = c.Attributes[0];
        foreach (var kv in main.NamedArguments)
        {
            if (kv.Key == "Skip" && kv.Value.Value is string s) skip = s;
            else if (kv.Key == "Timeout" && kv.Value.Value is int to) timeout = (uint)to;
            else if (kv.Key == "Persistent" && kv.Value.Value is true) flags |= FOomPersistent;
        }

        foreach (AttributeData a in m.GetAttributes())
        {
            switch (a.AttributeClass?.ToDisplayString())
            {
                case Ns + "NoLeakCheckAttribute": flags |= FNoLeak; break;
                case Ns + "ExpectKillAttribute": flags |= FExpectKill; break;
                case Ns + "CpusAttribute":
                    foreach (var kv in a.NamedArguments) if (kv.Key == "Min" && kv.Value.Value is int n) minCpus = (uint)n;
                    break;
                case Ns + "RequiresDeviceAttribute":
                    foreach (var kv in a.NamedArguments) if (kv.Key == "ClassCode") reqClass = Convert.ToUInt32(kv.Value.Value, CultureInfo.InvariantCulture);
                    break;
                case Ns + "TraitAttribute":
                    if (a.ConstructorArguments.Length == 2)
                        traits.Add(a.ConstructorArguments[0].Value + "=" + a.ConstructorArguments[1].Value);
                    break;
            }
        }

        Location loc = c.TargetNode.GetLocation();
        string path = loc.SourceTree?.FilePath ?? "";
        int pos = loc.SourceSpan.Start;
        var result = new List<CaseModel>();

        CaseModel Make(string display, string[] args) => new(
            ns, t.Name, t.TypeKind == TypeKind.Struct, t.IsStatic, partial, hasDispose,
            path, pos, m.Name, m.IsStatic, display, new EquatableArray<string>(args),
            skip, flags, timeout, minCpus, reqClass, new EquatableArray<string>(traits.ToArray()));

        if (kind != Kind.Theory)
        {
            result.Add(Make(m.Name, Array.Empty<string>()));
        }
        else
        {
            foreach (AttributeData row in m.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == Ns + "InlineDataAttribute"))
            {
                ImmutableArray<TypedConstant> values = row.ConstructorArguments.Length == 1 && row.ConstructorArguments[0].Kind == TypedConstantKind.Array
                    ? (row.ConstructorArguments[0].IsNull ? ImmutableArray<TypedConstant>.Empty : row.ConstructorArguments[0].Values)
                    : row.ConstructorArguments;
                if (values.Length != m.Parameters.Length) continue;

                var lits = new string[values.Length];
                var shown = new string[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    lits[i] = Literal(values[i], m.Parameters[i].Type);
                    shown[i] = m.Parameters[i].Name + ": " + Display(values[i]);
                }
                result.Add(Make(m.Name + "(" + string.Join(", ", shown) + ")", lits));
            }
        }
        return new EquatableArray<CaseModel>(result.ToArray());
    }

    private static string Literal(TypedConstant tc, ITypeSymbol target)
    {
        string full = target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (tc.IsNull) return "default(" + full + ")";
        switch (tc.Kind)
        {
            case TypedConstantKind.Enum:
                return "(" + full + ")(" + Convert.ToString(tc.Value, CultureInfo.InvariantCulture) + ")";
            case TypedConstantKind.Primitive:
                switch (tc.Value)
                {
                    case string s: return SymbolDisplay.FormatLiteral(s, true);
                    case char ch: return SymbolDisplay.FormatLiteral(ch, true);
                    case bool b: return b ? "true" : "false";
                    default: return "unchecked((" + full + ")(" + Convert.ToString(tc.Value, CultureInfo.InvariantCulture) + "))";
                }
            default: return "default(" + full + ")";
        }
    }

    private static string Display(TypedConstant tc)
    {
        if (tc.IsNull) return "null";
        if (tc.Kind == TypedConstantKind.Enum && tc.Type is INamedTypeSymbol et)
        {
            foreach (IFieldSymbol f in et.GetMembers().OfType<IFieldSymbol>())
                if (f.HasConstantValue && Equals(f.ConstantValue, tc.Value)) return f.Name;
        }
        return tc.Value switch
        {
            string s => "\"" + s + "\"",
            char ch => "'" + ch + "'",
            bool b => b ? "true" : "false",
            _ => Convert.ToString(tc.Value, CultureInfo.InvariantCulture) ?? "?",
        };
    }

    private static string Q(string s) => SymbolDisplay.FormatLiteral(s, true);

    private static void Emit(SourceProductionContext spc, List<CaseModel> cases, string target)
    {
        if (target == "Host") return;

        var groups = cases
            .Where(c => c.TypeIsPartial && (c.TypeIsStatic ? c.MethodIsStatic : c.TypeIsStruct))
            .GroupBy(c => c.FullType)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var entry = new StringBuilder();
        var manifest = new StringBuilder("// TestKit manifest: index<TAB>suite<TAB>case<TAB>traits\n");
        int suiteCount = 0, caseCount = 0;

        foreach (var g in groups)
        {
            var items = g.OrderBy(c => c.FilePath, StringComparer.Ordinal).ThenBy(c => c.Position).ToList();
            CaseModel f = items[0];
            string T = f.TypeName;

            var body = new StringBuilder();
            var str = new StringBuilder("    private static string __Str(uint id) => id switch\n    {\n");
            str.Append("        0 => ").Append(Q(f.FullType)).Append(",\n");
            var reg = new StringBuilder("    internal static void __Register(global::SharpOS.TestKit.TestRegistry* r)\n    {\n");

            string size = f.TypeIsStatic ? "0" : "(ulong)sizeof(" + T + ")";
            string ctor = f.TypeIsStatic ? "null" : "&__New";
            string dispose = !f.TypeIsStatic && f.HasDispose ? "&__Dispose" : "null";
            reg.Append("        uint s = r->AddSuite(").Append(size).Append(", ").Append(ctor).Append(", ")
               .Append(dispose).Append(", &__Str);\n");

            if (!f.TypeIsStatic)
            {
                body.Append("    private static void __New(void* m) { *(").Append(T).Append("*)m = new ").Append(T).Append("(); }\n");
                if (f.HasDispose) body.Append("    private static void __Dispose(void* m) { ((").Append(T).Append("*)m)->Dispose(); }\n");
            }

            for (int i = 0; i < items.Count; i++)
            {
                CaseModel c = items[i];
                string call = (c.MethodIsStatic ? T + "." : "((" + T + "*)s)->") + c.MethodName + "(" + string.Join(", ", c.Args) + ")";
                body.Append("    private static void __Run_").Append(i).Append("(void* s) { ").Append(call).Append("; }\n");

                uint nameId = (uint)(1 + 2 * i), skipId = c.Skip != null ? (uint)(2 + 2 * i) : 0;
                str.Append("        ").Append(nameId).Append(" => ").Append(Q(c.DisplayName)).Append(",\n");
                if (c.Skip != null) str.Append("        ").Append(skipId).Append(" => ").Append(Q(c.Skip)).Append(",\n");

                reg.Append("        r->AddCase(s, &__Run_").Append(i).Append(", ").Append(nameId).Append("u, ").Append(skipId)
                   .Append("u, (global::SharpOS.TestKit.CaseFlags)").Append(c.Flags).Append("u, ").Append(c.TimeoutMs)
                   .Append("u, ").Append(c.MinCpus).Append("u, ").Append(c.RequiredClass).Append("u);\n");

                manifest.Append("// TKM\t").Append(caseCount++).Append('\t').Append(f.FullType).Append('\t')
                        .Append(c.DisplayName.Replace('\t', ' ').Replace('\n', ' ')).Append('\t')
                        .Append(string.Join(";", c.Traits)).Append('\n');
            }

            str.Append("        _ => \"\",\n    };\n");
            reg.Append("    }\n");

            var file = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable\n");
            if (f.Namespace.Length != 0) file.Append("namespace ").Append(f.Namespace).Append("\n{\n");
            file.Append("unsafe partial ").Append(f.TypeIsStatic ? "class " : "struct ").Append(T).Append("\n{\n")
                .Append(body).Append(str).Append(reg).Append("}\n");
            if (f.Namespace.Length != 0) file.Append("}\n");

            spc.AddSource(f.FullType.Replace('.', '_') + ".TestKit.g.cs", file.ToString());
            entry.Append("            global::").Append(f.FullType).Append(".__Register(r);\n");
            suiteCount++;
        }

        spc.AddSource("TestKit.Entry.g.cs",
            "// <auto-generated/>\nnamespace SharpOS.TestKit\n{\n    internal static unsafe class TestKitEntry\n    {\n" +
            "        public const uint SuiteCount = " + suiteCount + ";\n        public const uint CaseCount = " + caseCount + ";\n" +
            "        public static TestRegistry* Build()\n        {\n" +
            "            TestRegistry* r = TestRegistry.Create(SuiteCount, CaseCount);\n            if (r == null) return null;\n" +
            entry + "            return r;\n        }\n    }\n}\n");
        spc.AddSource("TestKit.Manifest.g.cs", manifest.ToString());
    }
}
