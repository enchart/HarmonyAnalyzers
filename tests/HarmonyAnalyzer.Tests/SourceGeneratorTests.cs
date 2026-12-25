using HarmonyAnalyzer.Tests.Helpers;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class SourceGeneratorTests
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
        Assert.Contains("private static void ApplyPatch_0(", generated);
        Assert.DoesNotContain("private static void ApplyPatch_1(", generated);
    }
}