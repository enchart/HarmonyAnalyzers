using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.CodeFixes;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis.CodeActions;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class CodeRefactoringTests
{
    private static async Task AssertAllActionsAreLeavesAsync(ImmutableArray<CodeAction> actions)
    {
        foreach (var action in actions)
        {
            Assert.Empty(AnalyzerTestHelper.GetNestedActions(action));
            var operations = await action.GetOperationsAsync(CancellationToken.None);
            Assert.NotEmpty(operations);
            Assert.Contains(operations, op => op is ApplyChangesOperation);
        }
    }

    [Fact]
    public async Task EmptyParameterList_OffersFlatLeafActions_AndInjectsBulkOrIndividual()
    {
        const string source = """
                              using HarmonyLib;

                              public struct Counter
                              {
                                  public int Bump(int delta) => delta + 1;
                              }

                              [HarmonyPatch(typeof(Counter), nameof(Counter.Bump))]
                              public static class Patch
                              {
                                  static void Finalizer($$) { }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(source, provider);
        await AssertAllActionsAreLeavesAsync(actions);

        var titles = actions.Select(a => a.Title).ToArray();
        Assert.Equal(
            [
                "Add all missing target parameters",
                "Add 'ref Counter __instance'",
                "Add 'ref int __result'",
                "Add 'int delta'",
                "Add 'Exception __exception'"
            ],
            titles);

        var withAll = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add all missing target parameters");
        Assert.Contains("static void Finalizer(ref Counter __instance, ref int __result, int delta)", withAll);

        var withInstance = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add 'ref Counter __instance'");
        Assert.Contains("static void Finalizer(ref Counter __instance)", withInstance);

        var withException = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add 'Exception __exception'");
        Assert.Contains("using System;", withException);
        Assert.Contains("static void Finalizer(Exception __exception)", withException);

        // Ensure no HARM010 diagnostic is emitted for missing parameters
        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source.Replace("$$", string.Empty));
        Assert.DoesNotContain(diags, d => d.Id == "HARM010");
    }

    [Fact]
    public async Task BulkAction_AddsAndDeduplicatesRequiredUsings()
    {
        const string source = """
                              using HarmonyLib;

                              namespace DomainA
                              {
                                  public class Item { }
                                  public class Worker
                                  {
                                      public DomainB.Result Process(Item first, Item second, DomainB.Context ctx) => new();
                                  }
                              }

                              namespace DomainB
                              {
                                  public class Result { }
                                  public class Context { }
                              }

                              namespace Patches
                              {
                                  [HarmonyPatch(typeof(DomainA.Worker), nameof(DomainA.Worker.Process))]
                                  public static class WorkerPatch
                                  {
                                      static void Postfix($$) { }
                                  }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(source, provider);
        await AssertAllActionsAreLeavesAsync(actions);

        var titles = actions.Select(a => a.Title).ToArray();
        Assert.Equal(
            [
                "Add all missing target parameters",
                "Add 'Worker __instance'",
                "Add 'ref Result __result'"
            ],
            titles);

        var updated = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add all missing target parameters");

        Assert.Single(updated.Split('\n'), line => line.Trim() == "using DomainA;");
        Assert.Single(updated.Split('\n'), line => line.Trim() == "using DomainB;");
        Assert.Contains(
            "static void Postfix(Worker __instance, ref Result __result, Item first, Item second, Context ctx)",
            updated);
    }

    [Fact]
    public async Task PartiallyPopulatedParameterList_OmitsDeclared_AndAppendsRemaining()
    {
        const string source = """
                              using HarmonyLib;

                              public class NetSession
                              {
                                  public int Send(string payload) => payload.Length;
                              }

                              [HarmonyPatch(typeof(NetSession), nameof(NetSession.Send))]
                              public static class Patch
                              {
                                  static void Postfix(NetSession __instance$$) { }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(source, provider);
        await AssertAllActionsAreLeavesAsync(actions);

        var titles = actions.Select(a => a.Title).ToArray();
        Assert.Equal(
            [
                "Add all missing target parameters",
                "Add 'ref int __result'",
                "Add 'string payload'"
            ],
            titles);

        var updatedBulk = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add all missing target parameters");
        Assert.Contains("static void Postfix(NetSession __instance, ref int __result, string payload)", updatedBulk);

        var updatedSingle = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add 'ref int __result'");
        Assert.Contains("static void Postfix(NetSession __instance, ref int __result)", updatedSingle);
    }

    [Fact]
    public async Task SingleMissingCoreParameter_OmitsBulkAction()
    {
        const string source = """
                              using HarmonyLib;

                              public static class MathOps
                              {
                                  public static void Log(string message) { }
                              }

                              [HarmonyPatch(typeof(MathOps), nameof(MathOps.Log))]
                              public static class Patch
                              {
                                  static void Prefix($$) { }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(source, provider);
        await AssertAllActionsAreLeavesAsync(actions);

        var action = Assert.Single(actions);
        Assert.Equal("Add 'string message'", action.Title);

        var updated = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add 'string message'");
        Assert.Contains("static void Prefix(string message)", updated);
    }

    [Fact]
    public async Task CaretOutsideParameterList_OffersNothing()
    {
        const string onMethodName = """
                                    using HarmonyLib;

                                    public class Target { public void Run() { } }

                                    [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                    public static class Patch
                                    {
                                        static void Pre$$fix() { }
                                    }
                                    """;

        const string inBody = """
                              using HarmonyLib;

                              public class Target { public void Run() { } }

                              [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                              public static class Patch
                              {
                                  static void Prefix() { $$ }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        Assert.Empty(await AnalyzerTestHelper.GetCodeRefactoringsAsync(onMethodName, provider));
        Assert.Empty(await AnalyzerTestHelper.GetCodeRefactoringsAsync(inBody, provider));
    }

    [Fact]
    public async Task NonPatchMethod_OffersNothing()
    {
        const string source = """
                              public class Regular
                              {
                                  static void Prefix($$) { }
                              }
                              """;

        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(
            source,
            new AddHarmonyParameterCodeRefactoringProvider());
        Assert.Empty(actions);
    }

    [Fact]
    public async Task UnresolvedTarget_OffersNothing()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target { }

                              [HarmonyPatch(typeof(Target), "DoesNotExist")]
                              public static class Patch
                              {
                                  static void Prefix($$) { }
                              }
                              """;

        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(
            source,
            new AddHarmonyParameterCodeRefactoringProvider());
        Assert.Empty(actions);
    }

    [Fact]
    public async Task TranspilerAndReversePatch_OfferNothing()
    {
        const string transpiler = """
                                  using System.Collections.Generic;
                                  using HarmonyLib;

                                  public class Target { public void Run() { } }

                                  [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                  public static class Patch
                                  {
                                      static IEnumerable<CodeInstruction> Transpiler($$) => [];
                                  }
                                  """;

        const string reversePatch = """
                                    using HarmonyLib;

                                    public class Target { public void Run() { } }

                                    [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                    public static class Patch
                                    {
                                        [HarmonyReversePatch]
                                        static void Reverse($$) { }
                                    }
                                    """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        Assert.Empty(await AnalyzerTestHelper.GetCodeRefactoringsAsync(transpiler, provider));
        Assert.Empty(await AnalyzerTestHelper.GetCodeRefactoringsAsync(reversePatch, provider));
    }

    [Fact]
    public async Task AllCoreParametersAlreadyPresent_OffersNothing()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public int Add(int a, int b) => a + b;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Add))]
                              public static class Patch
                              {
                                  static void Postfix(
                                      Target __instance,
                                      ref int __result,
                                      int a,
                                      int b$$)
                                  {
                                  }
                              }
                              """;

        var actions = await AnalyzerTestHelper.GetCodeRefactoringsAsync(
            source,
            new AddHarmonyParameterCodeRefactoringProvider());
        Assert.Empty(actions);
    }
}