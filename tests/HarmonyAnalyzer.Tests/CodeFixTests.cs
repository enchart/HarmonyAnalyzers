using System.Linq;
using System.Threading.Tasks;
using HarmonyAnalyzer.CodeFixes;
using HarmonyAnalyzer.Tests.Helpers;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class CodeFixTests
{
    [Fact]
    public async Task HARM003_MakesPatchMethodStatic()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Run() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                              public class Patch
                              {
                                  [HarmonyPrefix]
                                  public void MyPrefix() { }
                              }
                              """;

        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM003",
            new MakePatchMethodStaticCodeFixProvider());

        Assert.Contains("public static void MyPrefix()", updated);
    }

    [Fact]
    public async Task HARM008_AddsHarmonyPatchAttribute()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Run() { }
                              }

                              public static class Patch
                              {
                                  [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                  [HarmonyPrefix]
                                  static void MyPrefix() { }
                              }
                              """;

        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM008",
            new AddHarmonyPatchAttributeCodeFixProvider());

        Assert.Contains("[HarmonyPatch]", updated);
        Assert.Contains("public static class Patch", updated);
    }

    [Fact]
    public async Task HARM009_ReplacesStringWithNameof_MethodAndProperty()
    {
        const string methodSource = """
                                    using HarmonyLib;

                                    public class Target
                                    {
                                        public void Run() { }
                                    }

                                    [HarmonyPatch(typeof(Target), "Run")]
                                    public static class Patch
                                    {
                                        static void Prefix() { }
                                    }
                                    """;

        var methodUpdated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            methodSource,
            "HARM009",
            new UseNameofCodeFixProvider());

        Assert.Contains("[HarmonyPatch(typeof(Target), nameof(Target.Run))]", methodUpdated);

        const string propSource = """
                                  using HarmonyLib;

                                  public class Target
                                  {
                                      public int Value { get; set; }
                                  }

                                  [HarmonyPatch(typeof(Target), "Value", MethodType.Getter)]
                                  public static class Patch
                                  {
                                      static void Postfix() { }
                                  }
                                  """;

        var propUpdated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            propSource,
            "HARM009",
            new UseNameofCodeFixProvider());

        Assert.Contains("[HarmonyPatch(typeof(Target), nameof(Target.Value), MethodType.Getter)]", propUpdated);
    }

    [Fact]
    public async Task HARM010_GroupsNestedActions_AndInjectsRefStructAndSpecials()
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
                                  static void Finalizer() { }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeFixProvider();
        var (topActions, _) = await AnalyzerTestHelper.GetCodeActionsAsync(source, "HARM010", provider);
        var group = Assert.Single(topActions);
        Assert.Equal("Add Harmony parameter...", group.Title);

        var nested = AnalyzerTestHelper.GetNestedActions(group);
        var titles = nested.Select(a => a.Title).ToArray();
        Assert.Contains("Add 'ref Counter __instance'", titles);
        Assert.Contains("Add 'ref int __result'", titles);
        Assert.Contains("Add 'int __result'", titles);
        Assert.Contains("Add 'int delta'", titles);
        Assert.Contains("Add 'object __state'", titles);
        Assert.Contains("Add 'MethodBase __originalMethod'", titles);
        Assert.Contains("Add 'bool __runOriginal'", titles);
        Assert.Contains("Add 'Exception __exception'", titles);

        var withInstance = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM010",
            provider,
            "Add 'ref Counter __instance'");
        Assert.Contains("static void Finalizer(ref Counter __instance)", withInstance);

        var withOriginalMethod = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM010",
            provider,
            "Add 'MethodBase __originalMethod'");
        Assert.Contains("using System.Reflection;", withOriginalMethod);
        Assert.Contains("static void Finalizer(MethodBase __originalMethod)", withOriginalMethod);
    }
}