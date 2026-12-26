using System.Linq;
using System.Threading.Tasks;
using HarmonyAnalyzer.CodeFixes;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis;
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
        var postFixDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(updated);
        Assert.DoesNotContain(postFixDiags, d => d.Id == "HARM008");
    }

    [Fact]
    public async Task HARM008_AddsHarmonyPatchAttribute_AndUsingHarmonyLib_WhenMissing()
    {
        const string source = """
                              public class Target
                              {
                                  public void Run() { }
                              }

                              public class UnmarkedPostfixPatch
                              {
                                  [HarmonyLib.HarmonyPostfix]
                                  static void OnPostfix() { }
                              }
                              """;

        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM008",
            new AddHarmonyPatchAttributeCodeFixProvider());

        Assert.Contains("using HarmonyLib;", updated);
        Assert.Contains("[HarmonyPatch]", updated);
        var postFixDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(updated);
        Assert.DoesNotContain(postFixDiags, d => d.Id == "HARM008");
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
    public async Task HARM010_ReadOnlyProperty_StringAndNameof_OffersOnlyGetterAndFixes()
    {
        const string stringSource = """
                                    using HarmonyLib;

                                    public class Target
                                    {
                                        public int ReadOnlyProp => 42;
                                    }

                                    [HarmonyPatch(typeof(Target), "ReadOnlyProp")]
                                    public static class PropPatch
                                    {
                                        static void Postfix(ref int __result) { }
                                    }
                                    """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(stringSource);
        var harm010 = Assert.Single(diags, d => d.Id == "HARM010");
        Assert.Equal(DiagnosticSeverity.Error, harm010.Severity);
        Assert.DoesNotContain(diags, d => d.Id == "HARM001");
        Assert.Contains("ReadOnlyProp", harm010.GetMessage());
        Assert.Contains("MethodType.Getter", harm010.GetMessage());

        var provider = new FixMethodTypeCodeFixProvider();
        var (actions, _) = await AnalyzerTestHelper.GetCodeActionsAsync(stringSource, "HARM010", provider);
        var singleAction = Assert.Single(actions);
        Assert.Equal("Add 'MethodType.Getter'", singleAction.Title);
        Assert.Empty(AnalyzerTestHelper.GetNestedActions(singleAction));

        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(stringSource, "HARM010", provider);
        Assert.Contains("[HarmonyPatch(typeof(Target), \"ReadOnlyProp\", MethodType.Getter)]", updated);

        const string nameofSource = """
                                    using HarmonyLib;

                                    public class Target
                                    {
                                        public int ReadOnlyProp => 42;
                                    }

                                    [HarmonyPatch(typeof(Target), nameof(Target.ReadOnlyProp))]
                                    public static class PropPatch
                                    {
                                        static void Postfix(ref int __result) { }
                                    }
                                    """;

        var nameofDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(nameofSource);
        Assert.Single(nameofDiags, d => d.Id == "HARM010");
        Assert.DoesNotContain(nameofDiags, d => d.Id == "HARM001");

        var nameofUpdated = await AnalyzerTestHelper.ApplyCodeFixAsync(nameofSource, "HARM010", provider);
        Assert.Contains("[HarmonyPatch(typeof(Target), nameof(Target.ReadOnlyProp), MethodType.Getter)]",
            nameofUpdated);
    }

    [Fact]
    public async Task HARM010_ReadWriteProperty_OffersBothFlatGetterAndSetterActions()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public int ReadWriteProp { get; set; }
                              }

                              [HarmonyPatch(typeof(Target), "ReadWriteProp")]
                              public static class PropPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.Single(diags, d => d.Id == "HARM010");
        Assert.DoesNotContain(diags, d => d.Id == "HARM001");

        var provider = new FixMethodTypeCodeFixProvider();
        var (actions, _) = await AnalyzerTestHelper.GetCodeActionsAsync(source, "HARM010", provider);
        Assert.Equal(new[] { "Add 'MethodType.Getter'", "Add 'MethodType.Setter'" },
            actions.Select(a => a.Title).ToArray());
        Assert.All(actions, a => Assert.Empty(AnalyzerTestHelper.GetNestedActions(a)));

        var getterUpdated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM010",
            provider,
            actionTitle: "Add 'MethodType.Getter'");
        Assert.Contains("[HarmonyPatch(typeof(Target), \"ReadWriteProp\", MethodType.Getter)]", getterUpdated);

        var setterUpdated = await AnalyzerTestHelper.ApplyCodeFixAsync(
            source,
            "HARM010",
            provider,
            actionTitle: "Add 'MethodType.Setter'");
        Assert.Contains("[HarmonyPatch(typeof(Target), \"ReadWriteProp\", MethodType.Setter)]", setterUpdated);
    }

    [Fact]
    public async Task HARM010_PropertyWithExplicitMethodTypeNormal_ReplacesNormalArgument()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public int ReadOnlyProp => 42;
                              }

                              [HarmonyPatch(typeof(Target), "ReadOnlyProp", MethodType.Normal)]
                              public static class PropPatch
                              {
                                  static void Postfix(ref int __result) { }
                              }
                              """;

        var provider = new FixMethodTypeCodeFixProvider();
        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(source, "HARM010", provider);
        Assert.Contains("[HarmonyPatch(typeof(Target), \"ReadOnlyProp\", MethodType.Getter)]", updated);
        Assert.DoesNotContain("MethodType.Normal", updated);
    }

    [Fact]
    public async Task HARM010_PropertyWithoutUsingHarmonyLib_AddsUsingDirective()
    {
        const string source = """
                              public class Target
                              {
                                  public int ReadOnlyProp => 42;
                              }

                              [HarmonyLib.HarmonyPatch(typeof(Target), "ReadOnlyProp")]
                              public static class PropPatch
                              {
                                  static void Postfix(ref int __result) { }
                              }
                              """;

        var provider = new FixMethodTypeCodeFixProvider();
        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(source, "HARM010", provider);
        Assert.Contains("using HarmonyLib;", updated);
        Assert.Contains("[HarmonyLib.HarmonyPatch(typeof(Target), \"ReadOnlyProp\", MethodType.Getter)]", updated);
    }

    [Fact]
    public async Task HARM010_NormalMethodWithMethodTypeGetterOrSetter_RemovesArgument()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void NormalMethod() { }
                              }

                              [HarmonyPatch(typeof(Target), "NormalMethod", MethodType.Getter)]
                              public static class MethodPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm010 = Assert.Single(diags, d => d.Id == "HARM010");
        Assert.Equal(DiagnosticSeverity.Error, harm010.Severity);
        Assert.DoesNotContain(diags, d => d.Id == "HARM001");
        Assert.Contains("NormalMethod", harm010.GetMessage());
        Assert.Contains("MethodType.Getter", harm010.GetMessage());

        var provider = new FixMethodTypeCodeFixProvider();
        var (actions, _) = await AnalyzerTestHelper.GetCodeActionsAsync(source, "HARM010", provider);
        var singleAction = Assert.Single(actions);
        Assert.Equal("Remove 'MethodType.Getter'", singleAction.Title);

        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(source, "HARM010", provider);
        Assert.Contains("[HarmonyPatch(typeof(Target), \"NormalMethod\")]", updated);
        Assert.DoesNotContain("MethodType.Getter", updated);
    }

    [Fact]
    public async Task HARM010_WriteOnlyProperty_OffersOnlySetter_AndNamedArgumentsPreserveStyle()
    {
        const string writeOnlySource = """
                                       using HarmonyLib;

                                       public class Target
                                       {
                                           private int _x;
                                           public int WriteOnly { set => _x = value; }
                                       }

                                       [HarmonyPatch(typeof(Target), methodName: "WriteOnly")]
                                       public static class WriteOnlyPatch
                                       {
                                           static void Prefix(int value) { }
                                       }
                                       """;

        var provider = new FixMethodTypeCodeFixProvider();
        var (actions, _) = await AnalyzerTestHelper.GetCodeActionsAsync(writeOnlySource, "HARM010", provider);
        var single = Assert.Single(actions);
        Assert.Equal("Add 'MethodType.Setter'", single.Title);

        var updated = await AnalyzerTestHelper.ApplyCodeFixAsync(writeOnlySource, "HARM010", provider);
        Assert.Contains("methodName: \"WriteOnly\", methodType: MethodType.Setter", updated);

        const string removeFirstArgSource = """
                                            using HarmonyLib;

                                            public class Target
                                            {
                                                public void Run() { }
                                            }

                                            [HarmonyPatch(methodType: MethodType.Setter, declaringType: typeof(Target), methodName: "Run")]
                                            public static class RemoveFirstPatch
                                            {
                                                static void Prefix() { }
                                            }
                                            """;

        var removed = await AnalyzerTestHelper.ApplyCodeFixAsync(removeFirstArgSource, "HARM010", provider);
        Assert.Contains("[HarmonyPatch(declaringType: typeof(Target), methodName: \"Run\")]", removed);
    }
}