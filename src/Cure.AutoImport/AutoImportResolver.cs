using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cure.AutoImport;

/// <summary>
/// Resolver pra-kompilasi. Keluarannya adalah impor C# yang sah (<c>global using static</c>,
/// alias <c>global using</c>), bukan sumber yang ditulis ulang: Roslyn tetap mengompilasi
/// dan mengikat hasil akhirnya secara statis (LAI-002, LAI-003).
/// <para>Aturan inti: tepat satu kandidat, atau berhenti. Tidak pernah menebak.</para>
/// </summary>
public static class AutoImportResolver
{
    private const int MaxRounds = 8;
    private static readonly SymbolDisplayFormat Fq = SymbolDisplayFormat.FullyQualifiedFormat;

    public static AutoImportResult Resolve(AutoImportRequest request)
    {
        var diagnostics = new List<LaiDiagnostic>();
        if (!request.Config.Enabled)
            return new AutoImportResult(Render(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()), diagnostics, Array.Empty<ResolvedImport>());

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: request.Defines);
        var trees = request.Sources
            .Select(s => CSharpSyntaxTree.ParseText(s.Text, parseOptions, s.Path, Encoding.UTF8))
            .ToList();
        bool topLevel = trees.Any(t => t.GetRoot() is CompilationUnitSyntax cu && cu.Members.OfType<GlobalStatementSyntax>().Any());
        var options = new CSharpCompilationOptions(
            topLevel ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable);
        var original = CSharpCompilation.Create(request.AssemblyName, trees, request.References, options);

        // 1) Qualifier → alias. Setiap qualifier harus menunjuk tepat satu asal simbol.
        var aliasLines = new List<string>();
        foreach (var (name, target) in request.Config.Qualifiers)
        {
            if (!SyntaxFacts.IsValidIdentifier(name))
            {
                diagnostics.Add(new(LaiIds.UnknownQualifier, LaiSeverity.Error, $"Qualifier '{name}' is not a valid C# identifier."));
                continue;
            }
            if (original.GlobalNamespace.GetMembers(name).Any())
            {
                diagnostics.Add(new(LaiIds.WouldChangeBinding, LaiSeverity.Error,
                    $"Qualifier '{name}' collides with an existing symbol '{name}'; the alias would change the meaning of code that already compiles. Choose another qualifier name."));
                continue;
            }
            var metadataName = target.StartsWith("global::", StringComparison.Ordinal) ? target["global::".Length..] : target;
            var types = FindTypes(original, metadataName);
            if (types.Count > 1)
            {
                diagnostics.Add(new(LaiIds.QualifierMultiple, LaiSeverity.Error,
                    $"Qualifier '{name}' points at '{metadataName}', which exists in {types.Count} assemblies: {string.Join(", ", types.Select(t => t.ContainingAssembly.Name).OrderBy(n => n, StringComparer.Ordinal))}."));
                continue;
            }
            if (types.Count == 1)
            {
                aliasLines.Add($"global using {name} = {types[0].ToDisplayString(Fq)};");
                continue;
            }
            if (FindNamespace(original.GlobalNamespace, metadataName) is not null)
            {
                aliasLines.Add($"global using {name} = global::{metadataName};");
                continue;
            }
            diagnostics.Add(new(LaiIds.UnknownQualifier, LaiSeverity.Error,
                $"Qualifier '{name}' points at '{metadataName}', which is not a type or namespace in the project references. A qualifier must map to the origin of a C# symbol, not to a NuGet package ID."));
        }
        aliasLines.Sort(StringComparer.Ordinal);

        // 2) Potret ikatan yang sudah sah, sebelum ada impor tambahan.
        var baseline = SnapshotBindings(original);

        // 3) Resolusi berulang sampai tidak ada kemajuan.
        var index = CandidateIndex.Build(original, request.Config, diagnostics);
        var staticImports = new SortedSet<string>(StringComparer.Ordinal);
        var namespaceImports = new SortedSet<string>(StringComparer.Ordinal);
        var resolved = new Dictionary<SyntaxNode, (string Name, string Origin, ImportKind Kind)>();
        var pending = new List<LaiDiagnostic>();

        for (int round = 0; round < MaxRounds; round++)
        {
            pending.Clear();
            var current = WithGenerated(original, parseOptions, aliasLines, staticImports, namespaceImports);
            bool progress = false;

            // Types first. A name that looks unbound only because its base type or receiver is
            // not imported yet must not be resolved on its own: it may bind normally afterwards.
            var all = current.GetDiagnostics();
            foreach (bool typePass in new[] { true, false })
            {
            foreach (var d in all)
            {
                if ((d.Id == "CS0246") != typePass) continue;
                if (d.Id is not ("CS0103" or "CS0246" or "CS1061") || d.Location.SourceTree is not { } tree || !trees.Contains(tree)) continue;
                var found = tree.GetRoot().FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true);
                var nameNode = found as SimpleNameSyntax ?? found.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().FirstOrDefault();
                if (nameNode is null || resolved.ContainsKey(nameNode)) continue;
                string name = nameNode.Identifier.ValueText;
                var model = current.GetSemanticModel(tree);
                var span = nameNode.GetLocation().GetLineSpan();
                (string? file, int line, int col) = (span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);

                List<string> candidates;
                var kind = ImportKind.Static;
                int arity = nameNode is GenericNameSyntax g ? g.TypeArgumentList.Arguments.Count : 0;
                bool qualifies = (nameNode.Parent is MemberAccessExpressionSyntax ma && ma.Expression == nameNode)
                    || (nameNode.Parent is QualifiedNameSyntax qn && qn.Left == nameNode);
                if (d.Id == "CS1061")
                {
                    // An extension method whose namespace is not imported yet.
                    if (nameNode.Parent is not MemberAccessExpressionSyntax access || access.Name != nameNode) continue;
                    var receiver = model.GetTypeInfo(access.Expression).Type;
                    if (receiver is null || receiver.TypeKind == TypeKind.Error) continue;
                    candidates = index.NamespacesForExtension(name, receiver);
                    if (candidates.Count == 0) continue; // an ordinary missing member: the C# compiler reports it
                    kind = ImportKind.Namespace;
                }
                else if (d.Id == "CS0246")
                {
                    candidates = index.NamespacesForType(name, arity);
                    if (candidates.Count == 0 && arity == 0 && nameNode.Parent is AttributeSyntax)
                        candidates = index.NamespacesForType(name + "Attribute", 0);
                    kind = ImportKind.Namespace;
                    if (candidates.Count == 0 && qualifies)
                    {
                        candidates = index.NamespacesNamed(name);
                        kind = ImportKind.Alias;
                    }
                }
                else if (nameNode.Parent is InvocationExpressionSyntax invocation && invocation.Expression == nameNode)
                {
                    candidates = new List<string>();
                    foreach (var type in index.TypesWithMethod(name))
                    {
                        var qualified = invocation.WithExpression(SyntaxFactory.MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression, SyntaxFactory.ParseName(type), nameNode.WithoutTrivia()));
                        var info = model.GetSpeculativeSymbolInfo(invocation.SpanStart, qualified, SpeculativeBindingOption.BindAsExpression);
                        if (info.Symbol is IMethodSymbol) candidates.Add(type);
                    }
                }
                else
                {
                    candidates = index.TypesWithValue(name);
                    if (candidates.Count == 0)
                    {
                        // A type named in an expression, as in 'A.GetList()'.
                        candidates = index.NamespacesForType(name, arity);
                        kind = ImportKind.Namespace;
                        if (candidates.Count == 0 && qualifies)
                        {
                            candidates = index.NamespacesNamed(name);
                            kind = ImportKind.Alias;
                        }
                    }
                }

                if (candidates.Count == 1)
                {
                    switch (kind)
                    {
                        case ImportKind.Namespace: progress |= namespaceImports.Add(candidates[0]); break;
                        case ImportKind.Static: progress |= staticImports.Add(candidates[0]); break;
                        default:
                            var line1 = $"global using {name} = {candidates[0]};";
                            if (!aliasLines.Contains(line1)) { aliasLines.Add(line1); aliasLines.Sort(StringComparer.Ordinal); progress = true; }
                            break;
                    }
                    resolved[nameNode] = (name, candidates[0], kind);
                }
                else if (candidates.Count > 1)
                {
                    candidates.Sort(StringComparer.Ordinal);
                    if (pending.Any(p => p.File == file && p.Line == line && p.Column == col)) continue;
                    pending.Add(new(LaiIds.Ambiguous, LaiSeverity.Error,
                        kind == ImportKind.Alias
                            ? $"'{name}' is ambiguous: {candidates.Count} namespaces end in '{name}' ({string.Join("; ", candidates)}). Write the full namespace, or map a qualifier in cure.json."
                            : $"'{name}' is ambiguous: {candidates.Count} valid candidates ({string.Join("; ", candidates.Select(c => c + "." + name))}). Write an explicit qualifier, for example '{candidates[0]}.{name}', or map a qualifier in cure.json.",
                        file, line, col) { Fixes = kind == ImportKind.Alias ? Array.Empty<LaiFix>() : UsingFixes(tree, file, candidates, kind) });
                }
                else if (index.Knows(name))
                {
                    pending.Add(new(LaiIds.NoCandidate, LaiSeverity.Error,
                        $"No candidate '{name}' matches this call (the arguments, symbol kind, or accessibility do not fit). Write the full name or check the arguments.",
                        file, line, col));
                }
                // Nama yang sama sekali tidak dikenal indeks dibiarkan untuk kompiler C# (CS0103/CS0246).
            }
            if (progress) break;
            }

            if (!progress) break;
        }
        diagnostics.AddRange(pending);

        // 4) Verifikasi: Roslyn mengikat ulang seluruh proyek dengan impor yang dihasilkan.
        var final = WithGenerated(original, parseOptions, aliasLines, staticImports, namespaceImports);
        var imports = new List<ResolvedImport>();
        foreach (var (node, (name, origin, kind)) in resolved.OrderBy(kv => kv.Key.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(kv => kv.Key.SpanStart))
        {
            var span = node.GetLocation().GetLineSpan();
            int line = span.StartLinePosition.Line + 1, col = span.StartLinePosition.Character + 1;
            var info = final.GetSemanticModel(node.SyntaxTree).GetSymbolInfo(node);
            var symbol = info.Symbol;
            // Overload resolution can stay open when an argument comes from a source generator, which
            // does not run here. The import is still right when every candidate has the same origin.
            if (symbol is null && info.CandidateSymbols.Length > 0
                && info.CandidateSymbols.Select(c => c.ContainingType?.ToDisplayString(Fq)).Distinct().Count() == 1)
                symbol = info.CandidateSymbols[0];
            string? actual = symbol switch
            {
                null => null,
                INamespaceSymbol ns => "global::" + ns.ToDisplayString(),
                INamedTypeSymbol type => "global::" + type.ContainingNamespace.ToDisplayString(),
                _ when kind == ImportKind.Static => symbol.ContainingType?.ToDisplayString(Fq),
                _ => "global::" + symbol.ContainingNamespace?.ToDisplayString(),
            };
            // Bound by ordinary C# rules to something else (a member, a local): that wins (LAI-004).
            if (actual is not null && actual != origin) continue;
            if (actual != origin)
            {
                diagnostics.Add(new(LaiIds.Ambiguous, LaiSeverity.Error,
                    $"'{name}' does not bind uniquely to '{origin}' once the imports are combined (C# sees: {actual ?? "ambiguous or unbound"}). Write an explicit qualifier.",
                    span.Path, line, col));
                continue;
            }
            imports.Add(new ResolvedImport(name, span.Path, line, origin));
            diagnostics.Add(new(LaiIds.Resolved, LaiSeverity.Hidden, $"'{name}' imported from {origin}.", span.Path, line, col));
        }

        // Tidak ada ikatan lama yang boleh berubah makna (LAI-004, LAI0006).
        foreach (var (node, before) in baseline)
        {
            var after = Key(final.GetSemanticModel(node.SyntaxTree).GetSymbolInfo(node).Symbol);
            if (after == before) continue;
            var span = node.GetLocation().GetLineSpan();
            diagnostics.Add(new(LaiIds.WouldChangeBinding, LaiSeverity.Error,
                $"Automatic import would change the binding of '{node.Identifier.ValueText}', which is already valid (before: {before}; after: {after ?? "ambiguous"}). Nothing was written.",
                span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
        }

        diagnostics.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.File, b.File);
            if (c != 0) return c;
            c = a.Line.CompareTo(b.Line);
            if (c != 0) return c;
            c = a.Column.CompareTo(b.Column);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        });
        return new AutoImportResult(Render(aliasLines, staticImports, namespaceImports), diagnostics, imports);
    }

    /// <summary>One 'using' per candidate, after the ones that are there: choosing is left to the developer.</summary>
    private static List<LaiFix> UsingFixes(SyntaxTree tree, string file, List<string> candidates, ImportKind kind)
    {
        var root = (CompilationUnitSyntax)tree.GetRoot();
        int line = root.Usings.Count > 0 ? root.Usings[^1].GetLocation().GetLineSpan().EndLinePosition.Line + 2
            : root.GetFirstToken().GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        return candidates.Select(c =>
        {
            string name = c.StartsWith("global::", StringComparison.Ordinal) ? c["global::".Length..] : c;
            return new LaiFix("using", name, file, line, $"using {(kind == ImportKind.Static ? "static " : "")}{name};\n");
        }).ToList();
    }

    private static CSharpCompilation WithGenerated(
        CSharpCompilation original, CSharpParseOptions parseOptions,
        IEnumerable<string> aliasLines, IEnumerable<string> staticImports, IEnumerable<string> namespaceImports)
    {
        var text = Render(aliasLines, staticImports, namespaceImports);
        return original.AddSyntaxTrees(CSharpSyntaxTree.ParseText(text, parseOptions, "CureAutoImports.g.cs", Encoding.UTF8));
    }

    /// <summary>Keluaran deterministik: masukan yang sama selalu menghasilkan byte yang sama.</summary>
    public static string Render(IEnumerable<string> aliasLines, IEnumerable<string> staticImports, IEnumerable<string> namespaceImports)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n");
        sb.Append("// Generated by Cure.AutoImport. Do not edit; change cure.json or the source instead.\n");
        foreach (var ns in namespaceImports) sb.Append("global using ").Append(ns).Append(";\n");
        foreach (var type in staticImports) sb.Append("global using static ").Append(type).Append(";\n");
        foreach (var alias in aliasLines) sb.Append(alias).Append('\n');
        return sb.ToString();
    }

    private static Dictionary<SimpleNameSyntax, string> SnapshotBindings(CSharpCompilation compilation)
    {
        var result = new Dictionary<SimpleNameSyntax, string>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (node.Parent is MemberAccessExpressionSyntax access && access.Name == node) continue;
                if (node.Parent is QualifiedNameSyntax qualified && qualified.Right == node) continue;
                if (node.Ancestors().OfType<UsingDirectiveSyntax>().Any()) continue;
                var key = Key(model.GetSymbolInfo(node).Symbol);
                if (key is not null) result[node] = key;
            }
        }
        return result;
    }

    private static string? Key(ISymbol? symbol) =>
        // The definition, not the construction: 'Task<T>' stays the same binding while T gets resolved.
        symbol is null ? null : symbol.Kind + ":" + symbol.OriginalDefinition.ToDisplayString(Fq) + "@" + (symbol.ContainingAssembly?.Name ?? "");

    internal static List<INamedTypeSymbol> FindTypes(CSharpCompilation compilation, string metadataName)
    {
        var result = new List<INamedTypeSymbol>();
        foreach (var assembly in AllAssemblies(compilation))
        {
            var type = assembly.GetTypeByMetadataName(metadataName);
            if (type is null) continue;
            bool own = SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly);
            if (type.DeclaredAccessibility == Accessibility.Public || own) result.Add(type);
        }
        return result;
    }

    internal static IEnumerable<IAssemblySymbol> AllAssemblies(CSharpCompilation compilation)
    {
        yield return compilation.Assembly;
        foreach (var reference in compilation.References)
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly) yield return assembly;
    }

    internal static INamespaceSymbol? FindNamespace(INamespaceSymbol root, string name)
    {
        INamespaceSymbol? current = root;
        foreach (var part in name.Split('.'))
        {
            current = current.GetNamespaceMembers().FirstOrDefault(n => n.Name == part);
            if (current is null) return null;
        }
        return current;
    }
}

internal enum ImportKind { Static, Namespace, Alias }

/// <summary>Indeks kandidat, dibangun dari referensi kompilasi yang sebenarnya, bukan pencarian teks.</summary>
internal sealed class CandidateIndex
{
    private static readonly SymbolDisplayFormat Fq = SymbolDisplayFormat.FullyQualifiedFormat;
    private readonly Dictionary<string, SortedSet<string>> _methods = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Name, int Arity), SortedSet<string>> _types = new();

    public List<string> TypesWithMethod(string name) => _methods.TryGetValue(name, out var set) ? set.ToList() : new List<string>();
    public List<string> TypesWithValue(string name) => _values.TryGetValue(name, out var set) ? set.ToList() : new List<string>();
    public List<string> NamespacesForType(string name, int arity) => _types.TryGetValue((name, arity), out var set) ? set.ToList() : new List<string>();
    private readonly Dictionary<string, List<(string Namespace, string? Receiver)>> _extensions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _namespaceTails = new(StringComparer.Ordinal);

    /// <summary>Namespaces (outside the framework) whose last segment is <paramref name="name"/>.</summary>
    public List<string> NamespacesNamed(string name) => _namespaceTails.TryGetValue(name, out var set) ? set.ToList() : new List<string>();

    /// <summary>Namespaces holding an extension method of this name that accepts the receiver.</summary>
    public List<string> NamespacesForExtension(string name, ITypeSymbol receiver)
    {
        if (!_extensions.TryGetValue(name, out var list)) return new List<string>();
        var shapes = new HashSet<string>(StringComparer.Ordinal) { "object" };
        for (ITypeSymbol? t = receiver; t is not null; t = t.BaseType) shapes.Add(t.OriginalDefinition.ToDisplayString(Fq));
        foreach (var i in receiver.AllInterfaces) shapes.Add(i.OriginalDefinition.ToDisplayString(Fq));
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (ns, shape) in list)
            if (shape is null || shapes.Contains(shape)) result.Add(ns);
        return result.ToList();
    }

    public bool Knows(string name) => _methods.ContainsKey(name) || _values.ContainsKey(name) || _types.Keys.Any(k => k.Name == name);

    public static CandidateIndex Build(CSharpCompilation compilation, AutoImportConfig config, List<LaiDiagnostic> diagnostics)
    {
        var index = new CandidateIndex();
        if (config.Sources.Count > 0)
        {
            foreach (var source in config.Sources.OrderBy(s => s, StringComparer.Ordinal))
            {
                var metadataName = source.StartsWith("global::", StringComparison.Ordinal) ? source["global::".Length..] : source;
                var types = AutoImportResolver.FindTypes(compilation, metadataName);
                if (types.Count > 0)
                {
                    foreach (var type in types) index.AddType(type, compilation, explicitSource: true);
                    continue;
                }
                var ns = AutoImportResolver.FindNamespace(compilation.GlobalNamespace, metadataName);
                if (ns is null)
                {
                    diagnostics.Add(new(LaiIds.UnknownQualifier, LaiSeverity.Error,
                        $"Auto-import source '{source}' is not a type or namespace in the project references."));
                    continue;
                }
                foreach (var type in ns.GetTypeMembers()) index.AddType(type, compilation, explicitSource: false);
            }
            return index;
        }

        foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace)) index.AddType(type, compilation, explicitSource: false);
        foreach (var reference in compilation.References)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly) continue;
            // The framework offers its types (and extension methods), never its static members:
            // 'WriteLine(...)' must not start meaning Console, Debug or Trace.
            bool framework = IsFrameworkAssembly(assembly.Name, (reference as PortableExecutableReference)?.FilePath);
            foreach (var type in AllTypes(assembly.GlobalNamespace)) index.AddType(type, compilation, explicitSource: false, framework);
        }
        return index;
    }

    private void AddType(INamedTypeSymbol type, CSharpCompilation compilation, bool explicitSource, bool framework = false)
    {
        bool own = SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly);
        if (type.DeclaredAccessibility != Accessibility.Public && !own) return;
        if (type.ContainingType is not null) return; // tipe bersarang: belum didukung di MVP

        if (!type.ContainingNamespace.IsGlobalNamespace)
        {
            var key = (type.Name, type.Arity);
            if (!_types.TryGetValue(key, out var namespaces)) _types[key] = namespaces = new SortedSet<string>(StringComparer.Ordinal);
            var full = type.ContainingNamespace.ToDisplayString();
            if (framework && (full.StartsWith("Internal", StringComparison.Ordinal) || full.StartsWith("FxResources", StringComparison.Ordinal))) return;
            namespaces.Add("global::" + full);

            if (!framework)
                for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
                    Add(_namespaceTails, ns.Name, "global::" + ns.ToDisplayString());

            if (type.IsStatic && !type.IsGenericType)
                foreach (var member in type.GetMembers())
                    if (member is IMethodSymbol { IsExtensionMethod: true, DeclaredAccessibility: Accessibility.Public } ext && ext.Parameters.Length > 0)
                    {
                        if (!_extensions.TryGetValue(ext.Name, out var list)) _extensions[ext.Name] = list = new();
                        var first = ext.Parameters[0].Type;
                        list.Add(("global::" + full, first is ITypeParameterSymbol ? null : first.OriginalDefinition.ToDisplayString(Fq)));
                    }
        }
        if (framework) return;

        // Anggota statis: kelas statis secara bawaan; tipe apa pun bila disebut eksplisit sebagai sumber.
        if (type.IsGenericType || !(type.IsStatic || explicitSource)) return;
        var display = type.ToDisplayString(Fq);
        foreach (var member in type.GetMembers())
        {
            if (!member.IsStatic || member.IsImplicitlyDeclared) continue;
            if (member.DeclaredAccessibility != Accessibility.Public && !(own && member.DeclaredAccessibility == Accessibility.Internal)) continue;
            switch (member)
            {
                case IMethodSymbol { MethodKind: MethodKind.Ordinary, IsExtensionMethod: false }:
                    Add(_methods, member.Name, display);
                    break;
                case IFieldSymbol or IPropertySymbol:
                    Add(_values, member.Name, display);
                    break;
            }
        }
    }

    private static void Add(Dictionary<string, SortedSet<string>> map, string name, string type)
    {
        if (!map.TryGetValue(name, out var set)) map[name] = set = new SortedSet<string>(StringComparer.Ordinal);
        set.Add(type);
    }

    private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers()) yield return type;
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var type in AllTypes(child)) yield return type;
    }

    /// <summary>
    /// A framework assembly comes from a targeting pack or the shared runtime. The name alone does
    /// not say so: Microsoft.Data.Sqlite is a NuGet package. The name is used only when there is no path.
    /// </summary>
    private static bool IsFrameworkAssembly(string name, string? path)
    {
        if (path is not null)
        {
            var p = path.Replace('\\', '/');
            return p.Contains("/packs/Microsoft.", StringComparison.OrdinalIgnoreCase)
                || p.Contains("/shared/Microsoft.", StringComparison.OrdinalIgnoreCase);
        }
        return name.StartsWith("System", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal)
            || name is "mscorlib" or "netstandard" or "WindowsBase";
    }
}
