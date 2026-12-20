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
        static class Relay
        {
            public static void Forward(Buffer b) => Channel.Send(b);
            public static void Twice(Buffer b) { Forward(b); }
            public static void Look(Buffer b) { Channel.Peek(b); }
            public static void Loop(Buffer b) { Loop(b); }
        }
        sealed class Box { public Box([Consumes] Buffer b) { } }
        sealed class Res : IDisposable { public int Value => 0; public void Dispose() { } }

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
            [OwnershipIds.UseAfterDispose] = ReportDiagnostic.Warn,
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

    // ---- moves followed through calls ------------------------------------------------------

    [Fact]
    public async Task A_method_that_hands_its_parameter_on_consumes_it_too()
    {
        var only = Assert.Single(await Run("int M() { var b = new Buffer(); Relay.Forward(b); return b.Length; }"));
        Assert.Equal(OwnershipIds.UseAfterMove, only.Id);
        Assert.Contains("'b' was moved into 'Forward', which passes it on to 'Send'", only.GetMessage());
    }

    [Fact]
    public async Task The_chain_is_followed_through_more_than_one_call()
    {
        var only = Assert.Single(await Run("int M() { var b = new Buffer(); Relay.Twice(b); return b.Length; }"));
        Assert.Contains("'Twice', which passes it on to 'Forward', then to 'Send'", only.GetMessage());
    }

    [Fact]
    public async Task A_method_that_only_borrows_does_not_consume()
    {
        Assert.Empty(await Run("int M() { var b = new Buffer(); Relay.Look(b); return b.Length; }"));
    }

    [Fact]
    public async Task A_method_that_only_calls_itself_does_not_consume()
    {
        Assert.Empty(await Run("int M() { var b = new Buffer(); Relay.Loop(b); return b.Length; }"));
    }

    [Fact]
    public async Task A_constructor_can_consume()
    {
        var only = Assert.Single(await Run("int M() { var b = new Buffer(); var box = new Box(b); return b.Length; }"));
        Assert.Contains("'b' was moved into 'Box'", only.GetMessage());
    }

    // ---- other names and fields ------------------------------------------------------------

    [Fact]
    public async Task Another_name_for_the_moved_value_is_moved_too()
    {
        var only = Assert.Single(await Run("int M() { var b = new Buffer(); var c = b; Channel.Send(b); return c.Length; }"));
        Assert.Contains("'c' was moved into 'Send'", only.GetMessage());
        Assert.Contains("another name for 'b'", only.GetMessage());
    }

    [Fact]
    public async Task Moving_the_copy_moves_the_original()
    {
        var only = Assert.Single(await Run("int M(Buffer a) { var c = a; Channel.Send(c); return a.Length; }"));
        Assert.Contains("'a' was moved into 'Send'", only.GetMessage());
    }

    [Fact]
    public async Task A_name_bound_after_the_move_is_a_different_value()
    {
        Assert.Empty(await Run("int M() { var b = new Buffer(); Channel.Send(b); b = new Buffer(); var c = b; return c.Length; }"));
    }

    [Fact]
    public async Task A_field_of_this_is_followed_inside_the_member()
    {
        var d = await Run("Buffer held = new Buffer(); int M() { Channel.Send(held); return this.held.Length; } int Other(C other) { Channel.Send(held); return other.held.Length; }");
        var only = Assert.Single(d);
        Assert.Contains("'held' was moved into 'Send'", only.GetMessage());
    }

    [Fact]
    public async Task Giving_the_field_a_new_value_restores_it()
    {
        Assert.Empty(await Run("Buffer held = new Buffer(); int M() { Channel.Send(held); this.held = new Buffer(); return held.Length; }"));
    }

    // ---- early exits -----------------------------------------------------------------------

    [Fact]
    public async Task A_move_followed_by_return_does_not_reach_the_code_after_the_block()
    {
        Assert.Empty(await Run("int M(bool done) { var b = new Buffer(); if (done) { Channel.Send(b); return 0; } return b.Length; }"));
    }

    [Fact]
    public async Task A_move_followed_by_break_does_not_repeat_in_the_loop()
    {
        Assert.Empty(await Run("void M(int n) { var b = new Buffer(); for (int i = 0; i < n; i++) { if (i == 3) { Channel.Send(b); break; } } }"));
    }

    // ---- CURE4003 --------------------------------------------------------------------------

    [Fact]
    public async Task Use_after_dispose_is_reported()
    {
        var only = Assert.Single(await Run("int M() { var r = new Res(); r.Dispose(); return r.Value; }"));
        Assert.Equal(OwnershipIds.UseAfterDispose, only.Id);
        Assert.Contains("'r' was disposed by 'Dispose'", only.GetMessage());
    }

    [Fact]
    public async Task Dispose_in_finally_after_the_last_use_is_fine()
    {
        Assert.Empty(await Run("int M() { var r = new Res(); try { return r.Value; } finally { r.Dispose(); } }"));
    }

    [Fact]
    public async Task Disposing_twice_is_reported()
    {
        var only = Assert.Single(await Run("void M() { var r = new Res(); r.Dispose(); r.Dispose(); }"));
        Assert.Equal(OwnershipIds.UseAfterDispose, only.Id);
    }

    [Fact]
    public async Task A_new_value_after_dispose_is_fine()
    {
        Assert.Empty(await Run("int M() { var r = new Res(); r.Dispose(); r = new Res(); return r.Value; }"));
    }
}
