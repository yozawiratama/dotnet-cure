using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cure.AutoImport;

/// <summary>What a program is made of and what needs what, each with the place in the code.</summary>
public sealed record ArchitectureMap(
    string Project,
    IReadOnlyList<MapEndpoint> Endpoints,
    IReadOnlyList<MapService> Workers,
    IReadOnlyList<MapService> Services,
    IReadOnlyList<MapModel> Models,
    IReadOnlyList<MapNote> Notes);

/// <param name="Id">The service this need leads to; null when it leaves the project or nothing provides it.</param>
/// <param name="State">"found", "outside" (provided by a package or the platform) or "missing".</param>
public sealed record MapNeed(string Type, string? Id, string State);

/// <param name="Route">Null when the address cannot be read from the code; <paramref name="Source"/> then shows what is written.</param>
public sealed record MapEndpoint(string Id, string Verb, string? Route, string Source, string? Group, IReadOnlyList<string> Takes, string Returns,
    IReadOnlyList<MapNeed> Needs, IReadOnlyList<string> Models, string File, int Line);

/// <param name="Lifetime">"singleton", "scoped", "transient", or "unknown" when the registration does not say.</param>
/// <param name="Implementation">Null when the instance comes from a factory or a package.</param>
public sealed record MapService(string Id, string Name, string? Implementation, string Lifetime, IReadOnlyList<MapNeed> Needs,
    IReadOnlyList<string> UsedBy, string File, int Line);

public sealed record MapModel(string Id, string Name, string Kind, IReadOnlyList<string> Members, IReadOnlyList<string> UsedBy, string File, int Line);

public sealed record MapNote(string Id, string Message, string File, int Line);

/// <summary>
/// The map comes from the same reading as the build check, so the picture and the check cannot
/// disagree. Nothing is run and nothing is guessed: what cannot be read is listed as such.
/// </summary>
public static partial class WiringWriter
{
    /// <summary>Ways to map an address that the map does not follow. They are named instead of left out.</summary>
    private static readonly HashSet<string> NotFollowed = new(StringComparer.Ordinal)
    {
        "Map", "MapMethods", "MapFallback", "MapFallbackToFile", "MapControllers", "MapControllerRoute", "MapDefaultControllerRoute",
        "MapHub", "MapGrpcService", "MapRazorPages", "MapRazorComponents", "MapHealthChecks", "MapOpenApi",
    };

    // They belong to the request or the platform and say nothing about the structure of the program.
    private static readonly HashSet<string> Plumbing = new(StringComparer.Ordinal)
    {
        "CancellationToken", "HttpContext", "HttpRequest", "HttpResponse", "ClaimsPrincipal", "ILogger", "ILoggerFactory", "IServiceProvider", "IServiceScopeFactory",
    };

    public static ArchitectureMap Map(AutoImportRequest request) => WriteWithMap(request).Map;

    /// <summary>Both results of one reading.</summary>
    public static (WiringResult Wiring, ArchitectureMap Map) WriteWithMap(AutoImportRequest request)
    {
        var (reader, compilation, own) = Analyse(request);
        return (Result(reader, compilation), new Mapper(reader, compilation, request.AssemblyName).Draw(own));
    }

    private sealed class Mapper(Reader reader, CSharpCompilation compilation, string project)
    {
        private readonly List<MapNote> _notes = new();

        public ArchitectureMap Draw(List<SyntaxTree> own)
        {
            foreach (var d in reader.Diagnostics) _notes.Add(new MapNote(d.Id, d.Message, d.File ?? "", d.Line));
            foreach (var (name, location) in reader.Unreadable)
                Note(location, $"The registration '{name}' cannot be read, so what it provides is not on the map.");

            var used = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            void Use(string? target, string by)
            {
                if (target is null || target == by) return;
                if (!used.TryGetValue(target, out var users)) used[target] = users = new SortedSet<string>(StringComparer.Ordinal);
                users.Add(by);
            }

            var registrations = reader.Registrations
                .Where(r => r.Implementation is not null || r.Lifetime != Lifetime.Unknown || InProject(r.Service))
                .Where(r => InProject(r.Service) || r.Implementation is not null && InProject(r.Implementation))
                .GroupBy(IdOf, StringComparer.Ordinal).Select(g => g.First()).OrderBy(IdOf, StringComparer.Ordinal).ToList();
            var known = registrations.Select(IdOf).ToHashSet(StringComparer.Ordinal);

            var endpoints = new List<MapEndpoint>();
            var carried = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var tree in own) ReadEndpoints(tree, known, endpoints, carried);
            endpoints = endpoints.OrderBy(e => e.Route ?? "~" + e.Source, StringComparer.Ordinal).ThenBy(e => e.Verb, StringComparer.Ordinal)
                .ThenBy(e => e.File, StringComparer.Ordinal).ThenBy(e => e.Line).ToList();

            var services = registrations.Select(r => (Registration: r, Needs: r.Implementation is { } type
                ? reader.Dependencies(type).SelectMany(p => Needs(p, known)).Distinct().ToList() : new List<MapNeed>())).ToList();
            foreach (var endpoint in endpoints)
            {
                foreach (var need in endpoint.Needs) Use(need.Id, endpoint.Id);
                foreach (var model in endpoint.Models) Use(model, endpoint.Id);
            }
            foreach (var (registration, needs) in services)
                foreach (var need in needs) Use(need.Id, IdOf(registration));

            var parts = registrations.SelectMany(r => new ITypeSymbol?[] { r.Service, r.Implementation }).OfType<INamedTypeSymbol>()
                .ToHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var models = Models(own, carried, parts);
            foreach (var registration in registrations)
                if (registration.Implementation is { } type && InProject(type))
                    foreach (var mentioned in Mentioned(type).Where(m => models.Contains(m, SymbolEqualityComparer.Default)))
                        Use(ModelId(mentioned), IdOf(registration));

            IReadOnlyList<string> UsersOf(string id) => used.TryGetValue(id, out var users) ? users.ToList() : Array.Empty<string>();
            MapService Service((Registration Registration, List<MapNeed> Needs) s)
            {
                var (file, line) = PlaceOf((ISymbol?)s.Registration.Implementation ?? s.Registration.Service, s.Registration.Location);
                string id = IdOf(s.Registration);
                return new MapService(id, Short(s.Registration.Service), s.Registration.Implementation is { } i ? Short(i) : null,
                    s.Registration.Lifetime.ToString().ToLowerInvariant(), s.Needs, UsersOf(id), file, line);
            }

            return new ArchitectureMap(project, endpoints,
                services.Where(s => s.Registration.IsWorker).Select(Service).ToList(),
                services.Where(s => !s.Registration.IsWorker).Select(Service).ToList(),
                models.Select(m =>
                {
                    var (file, line) = PlaceOf(m, m.Locations[0]);
                    return new MapModel(ModelId(m), Short(m), KindOf(m), Members(m), UsersOf(ModelId(m)), file, line);
                }).OrderBy(m => m.Id, StringComparer.Ordinal).ToList(),
                _notes.Distinct().OrderBy(n => n.File, StringComparer.Ordinal).ThenBy(n => n.Line).ThenBy(n => n.Id, StringComparer.Ordinal).ToList());
        }

        private static string IdOf(Registration r) => (r.IsWorker ? "worker:" : "service:") + Name(r.Service)
            + (r.Implementation is null || SymbolEqualityComparer.Default.Equals(r.Service, r.Implementation) ? "" : "=" + Name(r.Implementation));

        private static string ModelId(ITypeSymbol type) => "model:" + Name(type.OriginalDefinition);
        private static string Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

        private bool InProject(ITypeSymbol type) => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition.ContainingAssembly, compilation.Assembly);

        private static (string File, int Line) PlaceOf(ISymbol symbol, Location otherwise)
        {
            var span = (symbol.Locations.FirstOrDefault(l => l.IsInSource) ?? otherwise).GetLineSpan();
            return (span.Path, span.StartLinePosition.Line + 1);
        }

        private void Note(Location location, string message)
        {
            var span = location.GetLineSpan();
            _notes.Add(new MapNote("", message, span.Path, span.StartLinePosition.Line + 1));
        }

        // ---- endpoints -------------------------------------------------------------------------

        private void ReadEndpoints(SyntaxTree tree, HashSet<string> known, List<MapEndpoint> endpoints, HashSet<INamedTypeSymbol> carried)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax access) continue;
                string name = access.Name.Identifier.ValueText;
                bool verb = name is "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch";
                bool live = name == "Publish" && access.Name is GenericNameSyntax;
                if (!verb && !live && !NotFollowed.Contains(name)) continue;
                var info = model.GetSymbolInfo(call);
                if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol method) continue;
                if (live ? method.ContainingType.Name != "CureLive" : !IsRouteBuilder(model.GetTypeInfo(access.Expression).Type)) continue;
                var location = access.Name.GetLocation();
                if (!verb && !live)
                {
                    Note(location, $"'{name}' maps addresses in a way this map does not follow.");
                    continue;
                }
                if (call.ArgumentList.Arguments.Count == 0) continue;

                var address = call.ArgumentList.Arguments[0].Expression;
                string? route = model.GetConstantValue(address) is { HasValue: true, Value: string pattern }
                    && ApiContractWriter.Prefix(access.Expression, model, 0) is { } prefix ? ApiContractWriter.Join(prefix, pattern) : null;
                if (route is null) Note(address.GetLocation(), $"The address {address} cannot be read from the code: it is not a constant, or its group is made somewhere else.");

                var needs = new List<MapNeed>();
                var takes = new List<string>();
                var types = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                string returns = "";
                if (live)
                {
                    returns = Short(method.TypeArguments[0]);
                    Collect(method.TypeArguments[0], types);
                }
                else if (call.ArgumentList.Arguments.Count > 1 && ApiContractWriter.HandlerOf(call.ArgumentList.Arguments[1].Expression, model) is { } handler)
                {
                    foreach (var parameter in handler.Parameters)
                    {
                        if (Plumbing.Contains(parameter.Type.Name)) continue;
                        // On POST a class may be the body; it is a service when something registers it.
                        if (reader.Providers(parameter.Type).Count > 0 || Reader.IsServiceParameter(parameter, name[3..]))
                            needs.AddRange(Needs(parameter, known));
                        else
                        {
                            takes.Add(Short(parameter.Type) + " " + parameter.Name);
                            Collect(parameter.Type, types);
                        }
                    }
                    var result = Unwrap(handler.ReturnType);
                    returns = result.SpecialType == SpecialType.System_Void ? "" : Short(result);
                    Collect(result, types);
                }
                else Note(location, $"The handler of {route ?? address.ToString()} cannot be read, so what it uses is not on the map.");

                carried.UnionWith(types);
                var span = location.GetLineSpan();
                int line = span.StartLinePosition.Line + 1;
                string shown = live ? "LIVE" : name[3..].ToUpperInvariant();
                var group = call.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
                endpoints.Add(new MapEndpoint($"endpoint:{shown} {route ?? address.ToString()}@{Path.GetFileName(span.Path)}:{line}", shown, route, address.ToString(), group,
                    takes, returns, needs.Distinct().ToList(), types.Select(ModelId).Order(StringComparer.Ordinal).ToList(), span.Path, line));
            }
        }

        private static bool IsRouteBuilder(ITypeSymbol? type) =>
            type is not null && (type.Name == "IEndpointRouteBuilder" || type.AllInterfaces.Any(i => i.Name == "IEndpointRouteBuilder"));

        private static ITypeSymbol Unwrap(ITypeSymbol type) => type is INamedTypeSymbol { Name: "Task" or "ValueTask" } task
            && task.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" && task.TypeArguments.Length == 1 ? task.TypeArguments[0] : type;

        private IEnumerable<MapNeed> Needs(IParameterSymbol parameter, HashSet<string> known)
        {
            var type = parameter.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            if (Plumbing.Contains(type.Name)) yield break;
            // IEnumerable<T> asks for every registration of T.
            if (type is INamedTypeSymbol { Name: "IEnumerable", TypeArguments.Length: 1 } many && InProject(many.TypeArguments[0])) type = many.TypeArguments[0];
            var providers = reader.Providers(type).Select(IdOf).Where(known.Contains).Distinct(StringComparer.Ordinal).ToList();
            foreach (var id in providers) yield return new MapNeed(Short(type), id, "found");
            if (providers.Count > 0) yield break;
            bool outside = !InProject(type) || parameter.HasExplicitDefaultValue || reader.Unreadable.Count > 0
                || parameter.GetAttributes().Any(a => a.AttributeClass?.Name == "FromKeyedServicesAttribute");
            yield return new MapNeed(Short(type), null, outside ? "outside" : "missing");
        }

        // ---- models ----------------------------------------------------------------------------

        /// <summary>The project's own types inside a type: 'Results&lt;Ok&lt;List&lt;Todo&gt;&gt;, NotFound&gt;' carries Todo.</summary>
        private void Collect(ITypeSymbol type, HashSet<INamedTypeSymbol> into)
        {
            if (type is IArrayTypeSymbol array) { Collect(array.ElementType, into); return; }
            if (type is not INamedTypeSymbol named) return;
            if (!named.IsAnonymousType && InProject(named) && (named.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Enum)) into.Add(named.OriginalDefinition);
            foreach (var argument in named.TypeArguments) Collect(argument, into);
        }

        private HashSet<INamedTypeSymbol> Mentioned(INamedTypeSymbol type)
        {
            var found = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet && !m.IsImplicitlyDeclared))
            {
                Collect(method.ReturnType, found);
                foreach (var parameter in method.Parameters) Collect(parameter.Type, found);
            }
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsImplicitlyDeclared)) Collect(field.Type, found);
            return found;
        }

        /// <summary>Records, enums and structs, and any other class that an endpoint takes or returns.</summary>
        private HashSet<INamedTypeSymbol> Models(List<SyntaxTree> own, HashSet<INamedTypeSymbol> carried, HashSet<INamedTypeSymbol> parts)
        {
            var models = new HashSet<INamedTypeSymbol>(carried, SymbolEqualityComparer.Default);
            foreach (var tree in own)
            {
                var model = compilation.GetSemanticModel(tree);
                foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                    if (declaration is RecordDeclarationSyntax or EnumDeclarationSyntax or StructDeclarationSyntax && model.GetDeclaredSymbol(declaration) is { } type) models.Add(type);
            }
            models.RemoveWhere(m => parts.Contains(m));
            return models;
        }

        private static string KindOf(INamedTypeSymbol type) =>
            type.TypeKind == TypeKind.Enum ? "enum" : type.IsRecord ? "record" : type.TypeKind == TypeKind.Struct ? "struct" : "class";

        private static List<string> Members(INamedTypeSymbol type) => type.TypeKind == TypeKind.Enum
            ? type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => f.Name).ToList()
            : type.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && p.DeclaringSyntaxReferences.Length > 0)
                .Select(p => Short(p.Type) + " " + p.Name).ToList();
    }
}
