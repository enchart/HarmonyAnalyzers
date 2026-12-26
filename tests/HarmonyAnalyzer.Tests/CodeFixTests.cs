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
}