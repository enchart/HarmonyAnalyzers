using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.Analyzers;
using HarmonyAnalyzer.Generator;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace HarmonyAnalyzer.Tests;

public class SourceGeneratorTests(ITestOutputHelper output)
{
    [Fact]
    public void Generator_SkipsWhenNoHarmonyOrNoPatchClasses()
    {
        var (noHarmony, _, _) = AnalyzerTestHelper.RunSourceGenerator(
            "public class Foo { }",
            false);
        Assert.Null(noHarmony);

        var (noPatches, _, _) = AnalyzerTestHelper.RunSourceGenerator(
            "using HarmonyLib; public class Foo { }");
        Assert.Null(noPatches);
    }

    [Fact]
    public void Generator_EmitsDirectLookups_Metadata_Fallbacks_AndCompilesCleanly()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Reflection;
                              using HarmonyLib;

                              namespace Game
                              {
                                  public class Player
                                  {
                                      public int Health { get; set; }
                                      public Player(int hp) { Health = hp; }
                                      static Player() { }
                                      public void TakeDamage(int amount) { Health -= amount; }
                                      public void TakeDamage(ref int amount) { Health -= amount; }
                                      private void SecretHeal(int amount) { Health += amount; }
                                      public IEnumerable<int> Steps() { yield break; }
                                  }

                                  [HarmonyPatch(typeof(Player), nameof(Player.TakeDamage), new[] { typeof(int) }, new[] { ArgumentType.Ref })]
                                  public static class DamagePatch
                                  {
                                      [HarmonyPrefix]
                                      [HarmonyPriority(400)]
                                      [HarmonyBefore("other.mod")]
                                      [HarmonyAfter("base.mod")]
                                      private static bool Prefix(Player __instance, ref int amount) => true;

                                      [HarmonyPostfix]
                                      public static void Postfix(Player __instance) { }
                                  }

                                  [HarmonyPatch(typeof(Player), "SecretHeal")]
                                  public static class SecretPatch
                                  {
                                      static void Prefix(Player __instance, int amount) { }
                                  }

                                  [HarmonyPatch(typeof(Player), nameof(Player.Health), MethodType.Getter)]
                                  public static class HealthGetterPatch
                                  {
                                      static void Postfix(ref int __result) { }
                                  }

                                  [HarmonyPatch(typeof(Player), nameof(Player.Health), MethodType.Setter)]
                                  public static class HealthSetterPatch
                                  {
                                      static void Prefix(int value) { }
                                  }

                                  [HarmonyPatch(typeof(Player), MethodType.Constructor, new[] { typeof(int) })]
                                  public static class CtorPatch
                                  {
                                      static void Postfix(Player __instance, int hp) { }
                                  }

                                  [HarmonyPatch(typeof(Player), MethodType.StaticConstructor)]
                                  public static class StaticCtorPatch
                                  {
                                      static void Postfix() { }
                                  }

                                  [HarmonyPatch]
                                  public static class DynamicPatch
                                  {
                                      static bool Prepare() => true;
                                      static MethodBase TargetMethod() => typeof(Player).GetMethod(nameof(Player.TakeDamage), new[] { typeof(int) })!;
                                      static void Prefix() { }
                                  }

                                  [HarmonyPatch(typeof(Player), nameof(Player.Steps), MethodType.Enumerator)]
                                  public static class EnumPatch
                                  {
                                      static void Postfix() { }
                                  }

                                  public static class OuterContainer
                                  {
                                      [HarmonyPatch(typeof(Player), nameof(Player.Health), MethodType.Getter)]
                                      private static class PrivateNestedPatch
                                      {
                                          static void Postfix() { }
                                      }
                                  }

                                  public static class Entry
                                  {
                                      public static void Init()
                                      {
                                          var h = new Harmony("test.id");
                                          h.PatchAllGenerated();
                                      }
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) =
            AnalyzerTestHelper.RunSourceGenerator(source, includePatchCategory: false);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);

        // No HarmonyX-only APIs
        Assert.DoesNotContain("PatchAll(typeof(", generated);
        Assert.DoesNotContain("UnpatchSelf", generated);

        // No category methods when HarmonyPatchCategory is absent
        Assert.DoesNotContain("PatchCategoryGenerated", generated);
        Assert.DoesNotContain("PatchAllUncategorizedGenerated", generated);

        // Static lookups
        Assert.Contains(
            "AccessTools.Method(typeof(global::Game.Player), nameof(global::Game.Player.TakeDamage), new global::System.Type[] { typeof(int).MakeByRefType() })",
            generated);
        Assert.Contains("AccessTools.Method(typeof(global::Game.Player), \"SecretHeal\")", generated);
        Assert.Contains("AccessTools.PropertyGetter(typeof(global::Game.Player), nameof(global::Game.Player.Health))",
            generated);
        Assert.Contains("AccessTools.PropertySetter(typeof(global::Game.Player), nameof(global::Game.Player.Health))",
            generated);
        Assert.Contains(
            "AccessTools.Constructor(typeof(global::Game.Player), new global::System.Type[] { typeof(int) })",
            generated);
        Assert.Contains("typeof(global::Game.Player).TypeInitializer", generated);

        // Private patch method uses string literal, public uses nameof
        Assert.Contains("typeof(global::Game.DamagePatch).GetMethod(\"Prefix\"", generated);
        Assert.Contains("typeof(global::Game.DamagePatch).GetMethod(nameof(global::Game.DamagePatch.Postfix)",
            generated);

        // HarmonyMethod metadata preserved
        Assert.Contains("priority: 400", generated);
        Assert.Contains("before: new string[] { \"other.mod\" }", generated);
        Assert.Contains("after: new string[] { \"base.mod\" }", generated);

        // Dynamic fallbacks & private nested reflection
        Assert.Contains("harmony.CreateClassProcessor(typeof(global::Game.DynamicPatch)).Patch();", generated);
        Assert.Contains("harmony.CreateClassProcessor(typeof(global::Game.EnumPatch)).Patch();", generated);
        Assert.Contains("GetNestedType(\"PrivateNestedPatch\"", generated);
    }

    [Fact]
    public void Generator_EmitsCategoryMethods_WhenHarmonyPatchCategoryPresent()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void A() { }
                                  public void B() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.A))]
                              [HarmonyPatchCategory("UI")]
                              public static class UiPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.B))]
                              public static class CorePatch
                              {
                                  static void Prefix() { }
                              }

                              public static class Bootstrap
                              {
                                  public static void Init()
                                  {
                                      var h = new Harmony("test.id");
                                      h.PatchAllGenerated();
                                      h.PatchAllUncategorizedGenerated();
                                      h.PatchCategoryGenerated("UI");
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) =
            AnalyzerTestHelper.RunSourceGenerator(source, includePatchCategory: true);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);
        Assert.Contains("public static void PatchAllUncategorizedGenerated", generated);
        Assert.Contains("public static void PatchCategoryGenerated", generated);
        Assert.Contains("case \"UI\":", generated);
    }

    [Fact]
    public void Generator_DeduplicatesPartialClasses()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Work() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Work))]
                              public static partial class MultiPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Work))]
                              public static partial class MultiPatch
                              {
                                  static void Postfix() { }
                              }
                              """;

        var (generated, genDiags, outDiags) =
            AnalyzerTestHelper.RunSourceGenerator(source);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);
        Assert.Contains("global::MultiPatch.__ApplyGeneratedPatches(harmony);", generated);
        Assert.Equal(1, generated.Split("global::MultiPatch.__ApplyGeneratedPatches(harmony);").Length - 1);
        Assert.Equal(1, generated.Split("internal static void __ApplyGeneratedPatches(").Length - 1);
        Assert.DoesNotContain("private static void ApplyPatch_0(", generated);
    }

    [Fact]
    public void Generator_EmitsNameofForInternalAndPublic_AndStringLiteralForPrivate_OnNonPartialClass()
    {
        const string source = """
                              using HarmonyLib;

                              namespace Game
                              {
                                  public class Actor
                                  {
                                      public void Move() { }
                                  }

                                  [HarmonyPatch(typeof(Actor), nameof(Actor.Move))]
                                  public static class NonPartialPatch
                                  {
                                      [HarmonyPrefix]
                                      internal static bool InternalPrefix() => true;

                                      [HarmonyPostfix]
                                      public static void PublicPostfix() { }

                                      [HarmonyFinalizer]
                                      private static void PrivateFinalizer() { }
                                  }

                                  public static class Entry
                                  {
                                      public static void Init()
                                      {
                                          new Harmony("test.id").PatchAllGenerated();
                                      }
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) = AnalyzerTestHelper.RunSourceGenerator(source);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);
        Assert.DoesNotContain("__ApplyGeneratedPatches", generated);
        Assert.Contains(
            "typeof(global::Game.NonPartialPatch).GetMethod(nameof(global::Game.NonPartialPatch.InternalPrefix)",
            generated);
        Assert.Contains(
            "typeof(global::Game.NonPartialPatch).GetMethod(nameof(global::Game.NonPartialPatch.PublicPostfix)",
            generated);
        Assert.Contains("typeof(global::Game.NonPartialPatch).GetMethod(\"PrivateFinalizer\"", generated);
    }

    [Fact]
    public void Generator_EmitsPartialHelpersWithNameof_ForPartialAndNestedPartialClasses_AndRespectsFallbacks()
    {
        const string source = """
                              using HarmonyLib;

                              namespace Game
                              {
                                  public class Actor
                                  {
                                      public void Act() { }
                                      public void Idle() { }
                                      public void Jump() { }
                                      public void Rest() { }
                                  }

                                  [HarmonyPatch(typeof(Actor), nameof(Actor.Act))]
                                  public static partial class TopPartialPatch
                                  {
                                      private static bool Prefix() => true;
                                      private static void Postfix() { }
                                  }

                                  public static partial class PartialOuter
                                  {
                                      [HarmonyPatch(typeof(Actor), nameof(Actor.Idle))]
                                      internal static partial class NestedPartialPatch
                                      {
                                          private static void Prefix() { }
                                      }
                                  }

                                  public static class NonPartialOuter
                                  {
                                      [HarmonyPatch(typeof(Actor), nameof(Actor.Jump))]
                                      public static partial class PartialInsideNonPartialOuter
                                      {
                                          private static void Prefix() { }
                                      }
                                  }

                                  [HarmonyPatch(typeof(Actor), nameof(Actor.Rest))]
                                  public static partial class DynamicPartialPatch
                                  {
                                      static bool Prepare() => true;
                                      private static void Prefix() { }
                                  }

                                  public static class Entry
                                  {
                                      public static void Init()
                                      {
                                          new Harmony("test.id").PatchAllGenerated();
                                      }
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) = AnalyzerTestHelper.RunSourceGenerator(source);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);

        // Top-level partial class emits helper using nameof(...)
        Assert.Contains("global::Game.TopPartialPatch.__ApplyGeneratedPatches(harmony);", generated);
        Assert.Contains("public static partial class TopPartialPatch", generated);
        Assert.Contains("typeof(global::Game.TopPartialPatch).GetMethod(nameof(Prefix)", generated);
        Assert.Contains("typeof(global::Game.TopPartialPatch).GetMethod(nameof(Postfix)", generated);

        // Nested partial class inside partial outer emits enclosing partial type and helper
        Assert.Contains("global::Game.PartialOuter.NestedPartialPatch.__ApplyGeneratedPatches(harmony);", generated);
        Assert.Contains("public static partial class PartialOuter", generated);
        Assert.Contains("internal static partial class NestedPartialPatch", generated);
        Assert.Contains("typeof(global::Game.PartialOuter.NestedPartialPatch).GetMethod(nameof(Prefix)", generated);

        // Partial class inside non-partial outer falls back to HarmonyGeneratedPatches with string literal
        Assert.DoesNotContain("global::Game.NonPartialOuter.PartialInsideNonPartialOuter.__ApplyGeneratedPatches",
            generated);
        Assert.Contains("typeof(global::Game.NonPartialOuter.PartialInsideNonPartialOuter).GetMethod(\"Prefix\"",
            generated);

        // Partial class with dynamic hook keeps using CreateClassProcessor
        Assert.DoesNotContain("global::Game.DynamicPartialPatch.__ApplyGeneratedPatches", generated);
        Assert.Contains("harmony.CreateClassProcessor(typeof(global::Game.DynamicPartialPatch)).Patch();", generated);
    }

    [Fact]
    public void Generator_EmitsCategoryMethods_WithPartialPatchClasses()
    {
        const string source = """
                              using HarmonyLib;

                              namespace Game
                              {
                                  public class Target
                                  {
                                      public void A() { }
                                      public void B() { }
                                  }

                                  [HarmonyPatch(typeof(Target), nameof(Target.A))]
                                  [HarmonyPatchCategory("UI")]
                                  public static partial class UiPartialPatch
                                  {
                                      private static void Prefix() { }
                                  }

                                  [HarmonyPatch(typeof(Target), nameof(Target.B))]
                                  public static partial class CorePartialPatch
                                  {
                                      private static void Postfix() { }
                                  }

                                  public static class Bootstrap
                                  {
                                      public static void Init()
                                      {
                                          var h = new Harmony("test.id");
                                          h.PatchAllGenerated();
                                          h.PatchAllUncategorizedGenerated();
                                          h.PatchCategoryGenerated("UI");
                                      }
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) =
            AnalyzerTestHelper.RunSourceGenerator(source, includePatchCategory: true);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);
        Assert.Contains("public static void PatchAllUncategorizedGenerated", generated);
        Assert.Contains("public static void PatchCategoryGenerated", generated);
        Assert.Contains("case \"UI\":", generated);
        Assert.Contains("global::Game.UiPartialPatch.__ApplyGeneratedPatches(harmony);", generated);
        Assert.Contains("global::Game.CorePartialPatch.__ApplyGeneratedPatches(harmony);", generated);
        Assert.Contains("typeof(global::Game.UiPartialPatch).GetMethod(nameof(Prefix)", generated);
        Assert.Contains("typeof(global::Game.CorePartialPatch).GetMethod(nameof(Postfix)", generated);
    }

    [Fact]
    public async Task WarmVsColdTiming_GeneratorAndAnalyzer()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly("""
                                                                namespace ExternalGame
                                                                {
                                                                    public class NetSession
                                                                    {
                                                                        private int _token;
                                                                        private int SecretProp { get => _token; set => _token = value; }
                                                                        private void HandlePacket(int id, string payload) { _token = id; }
                                                                        public void Ping() { }
                                                                    }
                                                                }
                                                                """, "ExternalTimingLib");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              namespace Mod
                              {
                                  [HarmonyPatch(typeof(NetSession), "HandlePacket")]
                                  public static partial class HandlePacketPatch
                                  {
                                      private static void Prefix(NetSession __instance, int id, string payload) { }
                                  }

                                  [HarmonyPatch(typeof(NetSession), "SecretProp", MethodType.Getter)]
                                  public static class SecretPropPatch
                                  {
                                      private static void Postfix(ref int __result) { }
                                  }

                                  [HarmonyPatch(typeof(NetSession), nameof(NetSession.Ping))]
                                  public static class PingPatch
                                  {
                                      private static void Postfix() { }
                                  }
                              }
                              """;

        var compilation = AnalyzerTestHelper.CreateCompilation(source, additionalReferences: [extRef]);
        var generator = new PatchAllSourceGenerator().AsSourceGenerator();
        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new HarmonyPatchAnalyzer());

        var genTimes = new double[6];
        var anaTimes = new double[6];

        for (var i = 0; i < 6; i++)
        {
            var swGen = Stopwatch.StartNew();
            var driver = CSharpGeneratorDriver.Create(generator);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var updatedComp, out var genDiags);
            swGen.Stop();
            genTimes[i] = swGen.Elapsed.TotalMilliseconds;
            Assert.Empty(genDiags);

            var swAna = Stopwatch.StartNew();
            var withAnalyzers = updatedComp.WithAnalyzers(analyzers);
            var anaDiags = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
            swAna.Stop();
            anaTimes[i] = swAna.Elapsed.TotalMilliseconds;
            Assert.DoesNotContain(anaDiags, d => d.Severity == DiagnosticSeverity.Error);
        }

        output.WriteLine(
            $"Generator (ms): cold={genTimes[0]:F2}, warm=[{string.Join(", ", genTimes.Skip(1).Select(t => t.ToString("F2", CultureInfo.InvariantCulture)))}], warmAvg={genTimes.Skip(1).Average():F2}");
        output.WriteLine(
            $"Analyzer  (ms): cold={anaTimes[0]:F2}, warm=[{string.Join(", ", anaTimes.Skip(1).Select(t => t.ToString("F2", CultureInfo.InvariantCulture)))}], warmAvg={anaTimes.Skip(1).Average():F2}");
    }

    [Fact]
    public void IncrementalGenerator_MethodBodyEdit_CachesOutput()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly("""
                                                                namespace ExternalGame
                                                                {
                                                                    public class SecretEngine
                                                                    {
                                                                        private void TickInternal(int frame) { }
                                                                    }
                                                                }
                                                                """, "ExternalIncrementalLib");

        const string sourceV1 = """
                                using HarmonyLib;
                                using ExternalGame;

                                namespace Mod
                                {
                                    public class LocalTarget
                                    {
                                        public void Run(int value) { }
                                    }

                                    [HarmonyPatch(typeof(LocalTarget), nameof(LocalTarget.Run))]
                                    public static partial class LocalPatch
                                    {
                                        private static void Prefix(int value)
                                        {
                                            var marker = value + 1;
                                        }
                                    }

                                    [HarmonyPatch(typeof(SecretEngine), "TickInternal")]
                                    public static class ExternalPatch
                                    {
                                        private static void Postfix(SecretEngine __instance, int frame)
                                        {
                                            var seen = frame;
                                        }
                                    }
                                }
                                """;

        var sourceV2 = sourceV1.Replace("var marker = value + 1;", "var marker = value + 42;");

        var compilation1 = AnalyzerTestHelper.CreateCompilation(sourceV1, additionalReferences: [extRef]);
        var originalTree = compilation1.SyntaxTrees.Single(t => t.FilePath == "Test.cs");
        var updatedTree = CSharpSyntaxTree.ParseText(
            sourceV2,
            (CSharpParseOptions)originalTree.Options,
            originalTree.FilePath);
        var compilation2 = compilation1.ReplaceSyntaxTree(originalTree, updatedTree);

        var driverOptions = new GeneratorDriverOptions(
            IncrementalGeneratorOutputKind.None,
            true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PatchAllSourceGenerator().AsSourceGenerator()],
            driverOptions: driverOptions);

        driver = driver.RunGenerators(compilation1);
        var result1 = driver.GetRunResult().Results.Single();
        Assert.Single(result1.GeneratedSources);
        Assert.Empty(result1.Diagnostics);

        driver = driver.RunGenerators(compilation2);
        var result2 = driver.GetRunResult().Results.Single();
        Assert.Single(result2.GeneratedSources);
        Assert.Empty(result2.Diagnostics);

        var outputSteps = result2.TrackedOutputSteps
            .SelectMany(kvp => kvp.Value)
            .SelectMany(step => step.Outputs)
            .ToList();
        Assert.NotEmpty(outputSteps);
        Assert.All(outputSteps, stepOutput =>
            Assert.True(
                stepOutput.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                $"Expected Cached or Unchanged on method-body edit, but got {stepOutput.Reason}."));
    }

    [Fact]
    public void IncrementalGenerator_NoHarmonyPatchAttributes_EmitsNothingAndExitsCleanly()
    {
        const string source = """
                              using HarmonyLib;

                              namespace Mod
                              {
                                  public class PlainService
                                  {
                                      public int Compute(int x) => x * 2;
                                  }
                              }
                              """;

        var compilation = AnalyzerTestHelper.CreateCompilation(source);
        var driverOptions = new GeneratorDriverOptions(
            IncrementalGeneratorOutputKind.None,
            true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new PatchAllSourceGenerator().AsSourceGenerator()],
            driverOptions: driverOptions);

        driver = driver.RunGenerators(compilation);
        var runResult = driver.GetRunResult();
        var genResult = runResult.Results.Single();

        Assert.Empty(genResult.Diagnostics);
        Assert.Empty(genResult.GeneratedSources);
        Assert.Empty(runResult.GeneratedTrees);
    }

    [Fact]
    public void Generator_SkipsOpenGenericPatchClass_Cleanly()
    {
        const string source = """
                              using HarmonyLib;

                              namespace Mod
                              {
                                  public class Target
                                  {
                                      public void Run() { }
                                  }

                                  [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                  public static class GenericPatch<T>
                                  {
                                      private static void Prefix() { }
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) = AnalyzerTestHelper.RunSourceGenerator(source);
        Assert.Null(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);
    }
}