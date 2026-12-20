using Cure.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cure.Tests;

/// <summary>Spike: ownership rules checked at compile time (CURE4001, CURE4002).</summary>
public class OwnershipTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        [AttributeUsage(AttributeTargets.Parameter)] sealed class ConsumesAttribute : Attribute { }
        sealed class Buffer { public int Length => 0; }
        static class Channel { public static void Send([Consumes] Buffer b) { } public static void Peek(Buffer b) { } }

        """;

    // The rules are off by default (experimental), so the test turns them on like a project would.
    private static async Task<List<Diagnostic>> Run(string body)
    {
        var compilation = RoslynHelpers.Compile("Analyzed", Prelude + "class C {\n" + body + "\n}");
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, "test source must compile: " + string.Join("\n", errors));
        compilation = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
        {
            [OwnershipIds.UseAfterMove] = ReportDiagnostic.Warn,
            [OwnershipIds.SharedMutableCapture] = ReportDiagnostic.Warn,
        }));
        var all = await compilation.WithAnalyzers(System.Collections.Immutable.ImmutableArray.Create<Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer>(new OwnershipAnalyzer())).GetAnalyzerDiagnosticsAsync();
        return all.Where(d => d.Id.StartsWith("CURE4", StringComparison.Ordinal)).ToList();
    }

    [Fact]
    public async Task The_rules_are_off_until_a_project_turns_them_on()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync(Prelude + "class C { void M(Buffer b) { Channel.Send(b); Channel.Send(b); } }", new OwnershipAnalyzer());
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Use_after_move_is_reported_once_at_the_first_use()
    {
        var d = await Run("int M() { var b = new Buffer(); Channel.Send(b); var n = b.Length; return n + b.Length; }");
        var only = Assert.Single(d);
        Assert.Equal(OwnershipIds.UseAfterMove, only.Id);
        Assert.Contains("'b' was moved into 'Send'", only.GetMessage());
    }

    [Fact]
    public async Task Borrowing_before_the_move_and_no_use_after_is_fine()
    {
        Assert.Empty(await Run("void M() { var b = new Buffer(); Channel.Peek(b); var n = b.Length; Channel.Send(b); }"));
    }

    [Fact]
    public async Task A_new_value_restores_ownership()
    {
        Assert.Empty(await Run("int M() { var b = new Buffer(); Channel.Send(b); b = new Buffer(); return b.Length; }"));
    }

    [Fact]
    public async Task Moving_twice_is_a_use_after_move()
    {
        Assert.Single(await Run("void M(Buffer b) { Channel.Send(b); Channel.Send(b); }"));
    }

    [Fact]
    public async Task Exclusive_branches_do_not_conflict_but_a_use_after_the_if_does()
    {
        Assert.Empty(await Run("int M(bool c) { var b = new Buffer(); if (c) { Channel.Send(b); return 0; } else { return b.Length; } }"));
        Assert.Single(await Run("int M(bool c) { var b = new Buffer(); if (c) Channel.Send(b); return b.Length; }"));
    }

    [Fact]
    public async Task Move_inside_a_loop_is_reported_unless_the_value_is_per_iteration()
    {
        Assert.Single(await Run("void M() { var b = new Buffer(); for (int i = 0; i < 3; i++) Channel.Send(b); }"));
        Assert.Empty(await Run("void M() { for (int i = 0; i < 3; i++) { var b = new Buffer(); Channel.Send(b); } }"));
        Assert.Empty(await Run("void M() { var b = new Buffer(); while (true) { Channel.Send(b); b = new Buffer(); } }"));
    }

    [Fact]
    public async Task Task_that_writes_a_shared_local_is_a_data_race()
    {
        var d = await Run("async Task M() { int count = 0; var t = Task.Run(() => { count++; }); count += 1; await t; }");
        var only = Assert.Single(d);
        Assert.Equal(OwnershipIds.SharedMutableCapture, only.Id);
        Assert.Contains("'count'", only.GetMessage());
    }

    [Fact]
    public async Task Task_that_changes_a_shared_list_is_a_data_race()
    {
        var d = await Run("async Task M() { var items = new List<int>(); await Task.Run(() => items.Add(1)); }");
        Assert.Equal(OwnershipIds.SharedMutableCapture, Assert.Single(d).Id);
    }

    [Fact]
    public async Task Reading_shared_state_task_local_state_and_interlocked_are_fine()
    {
        Assert.Empty(await Run("""
            async Task<int> M(int seed)
            {
                int total = 0;
                var names = new List<string> { "a" };
                var t = Task.Run(() =>
                {
                    int local = seed + names.Count;       // reads only
                    local++;                              // the task's own variable
                    var mine = new List<int>(); mine.Add(local);
                    Interlocked.Add(ref total, local);    // atomic
                    return local;
                });
                return await t;
            }
            """));
    }
}
