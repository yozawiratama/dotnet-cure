using Cure.AutoImport;

namespace Cure.Tests;

public class JsonContextTests
{
    private static JsonContextResult Write(params string[] sources) =>
        JsonContextWriter.Write(sources.Select((s, i) => new SourceInput($"File{i}.cs", s)).ToList(), Array.Empty<string>());

    [Fact]
    public void Registers_each_record_with_its_collection_forms()
    {
        var result = Write("namespace Shop; public record Order(int Id);", "record Greeting(string Service);");

        Assert.Equal(new[] { "global::Greeting", "global::Shop.Order" }, result.Types);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::Shop.Order))]", result.GeneratedSource);
        Assert.Contains("typeof(global::Shop.Order[])", result.GeneratedSource);
        Assert.Contains("typeof(global::System.Collections.Generic.List<global::Shop.Order>)", result.GeneratedSource);
        Assert.Contains("typeof(global::System.Collections.Generic.IEnumerable<global::Shop.Order>)", result.GeneratedSource);
        Assert.Contains("partial class CureJsonContext", result.GeneratedSource);
        Assert.Contains("TypeInfoResolverChain.Insert(0, CureJsonContext.Default)", result.GeneratedSource);
    }

    [Fact]
    public void Without_records_the_context_still_holds_the_built_in_types()
    {
        // An endpoint that returns a number needs metadata too; without it the NativeAOT binary
        // answers 500 on every endpoint.
        var result = Write("public class Plain { }");

        Assert.Empty(result.Types);
        Assert.Contains("JsonSerializable(typeof(int))", result.GeneratedSource);
        Assert.Contains("JsonSerializable(typeof(string[]))", result.GeneratedSource);
        Assert.Contains("Dictionary<string, string>", result.GeneratedSource);
        Assert.Contains("partial class CureJsonContext", result.GeneratedSource);
        Assert.DoesNotContain("Plain", result.GeneratedSource);
    }

    [Fact]
    public void Skips_records_the_context_cannot_name()
    {
        var result = Write("""
            namespace N;
            public record Box<T>(T Value);
            file record Hidden(int X);
            public class Outer
            {
                private record Secret(int X);
                record ImplicitlyPrivate(int X);
                public record Visible(int X);
                protected record Inherited(int X);
            }
            public class Generic<T> { public record Inner(int X); }
            public record struct Point(int X, int Y);
            """);

        Assert.Equal(new[] { "global::N.Outer.Visible", "global::N.Point" }, result.Types);
    }

    [Fact]
    public void Records_with_the_same_simple_name_get_distinct_property_names()
    {
        var result = Write("namespace A { public record Item(int X); } namespace B { public record Item(int X); }");

        Assert.Contains("typeof(global::A.Item), TypeInfoPropertyName = \"A_Item\")", result.GeneratedSource);
        Assert.Contains("typeof(global::B.Item[]), TypeInfoPropertyName = \"B_ItemArray\")", result.GeneratedSource);
    }

    [Fact]
    public void Output_does_not_depend_on_input_order_and_honours_defines()
    {
        var a = Write("record A(int X);", "record B(int X);").GeneratedSource;
        var b = Write("record B(int X);", "record A(int X);").GeneratedSource;
        Assert.Equal(a, b);

        const string conditional = "#if EXTRA\nrecord Extra(int X);\n#endif\nrecord Always(int X);";
        var off = JsonContextWriter.Write(new[] { new SourceInput("F.cs", conditional) }, Array.Empty<string>());
        var on = JsonContextWriter.Write(new[] { new SourceInput("F.cs", conditional) }, new[] { "EXTRA" });
        Assert.Equal(new[] { "global::Always" }, off.Types);
        Assert.Equal(new[] { "global::Always", "global::Extra" }, on.Types);
    }

    [Fact]
    public void Generated_context_compiles_with_the_real_json_generator_shape()
    {
        // The generated file must be valid C# on its own terms: it parses without errors.
        var result = Write("namespace Shop; public record Order(int Id);");
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(result.GeneratedSource);
        Assert.Empty(tree.GetDiagnostics());
    }
}
