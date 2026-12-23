using Cure.Analyzers;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cure.Tests;

public class HelpLinkTests
{
    [Fact]
    public void No_diagnostic_links_to_an_address_that_does_not_exist()
    {
        var descriptors = typeof(AsyncUsageAnalyzer).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(DiagnosticAnalyzer)))
            .SelectMany(t => ((DiagnosticAnalyzer)Activator.CreateInstance(t, nonPublic: true)!).SupportedDiagnostics)
            .ToList();

        Assert.NotEmpty(descriptors);
        Assert.DoesNotContain(descriptors, d => d.HelpLinkUri.Contains(".invalid", StringComparison.Ordinal));
        // Either no link at all, or one that leads to this very diagnostic.
        Assert.All(descriptors, d => Assert.True(d.HelpLinkUri.Length == 0
            || (Uri.IsWellFormedUriString(d.HelpLinkUri, UriKind.Absolute) && d.HelpLinkUri.EndsWith("#" + d.Id, StringComparison.Ordinal))));
    }
}
