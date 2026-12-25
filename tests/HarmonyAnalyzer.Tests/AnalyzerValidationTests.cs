using System.Linq;
using System.Threading.Tasks;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class AnalyzerValidationTests
{
    [Fact]
    public async Task HARM001_TargetMethodNotFound_ReportsError()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void RealMethod() { }
                              }

                              [HarmonyPatch(typeof(Target), "MissingMethod")]
                              public static class Patch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == "HARM001" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HARM001_PrivateAndInheritedMembers_NoError()
    {
        const string source = """
                              using HarmonyLib;

                              public class BaseTarget
                              {
                                  private int _secret = 1;
                                  protected void BaseWork(int x) { }
                              }

                              public class DerivedTarget : BaseTarget
                              {
                                  private string SecretMethod() => "ok";
                              }

                              [HarmonyPatch(typeof(DerivedTarget), "SecretMethod")]
                              public static class PrivatePatch
                              {
                                  static void Postfix(DerivedTarget __instance, string __result, int ____secret) { }
                              }

                              [HarmonyPatch(typeof(DerivedTarget), nameof(BaseTarget.BaseWork))]
                              public static class InheritedPatch
                              {
                                  static void Prefix(DerivedTarget __instance, int x) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HARM002_AmbiguousOverload_ReportsError_AndDisambiguatedResolves()
    {
        const string ambiguous = """
                                 using HarmonyLib;

                                 public class Target
                                 {
                                     public void Foo(int x) { }
                                     public void Foo(string s) { }
                                 }

                                 [HarmonyPatch(typeof(Target), nameof(Target.Foo))]
                                 public static class Patch
                                 {
                                     static void Prefix() { }
                                 }
                                 """;

        var ambDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(ambiguous);
        Assert.Contains(ambDiags, d => d.Id == "HARM002" && d.Severity == DiagnosticSeverity.Error);

        const string disambiguated = """
                                     using HarmonyLib;

                                     public class Target
                                     {
                                         public void Foo(int x) { }
                                         public void Foo(ref int x) { }
                                         public void Foo(string s) { }
                                     }

                                     [HarmonyPatch(typeof(Target), nameof(Target.Foo), new[] { typeof(int) }, new[] { ArgumentType.Ref })]
                                     public static class Patch
                                     {
                                         static void Prefix(ref int x) { }
                                     }
                                     """;

        var okDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(disambiguated);
        Assert.DoesNotContain(okDiags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HARM003_NonStaticPatchMethod_ReportsError()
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

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == "HARM003" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HARM004_InvalidInstanceParameter_StaticAndWrongType()
    {
        const string staticTarget = """
                                    using HarmonyLib;

                                    public class Target
                                    {
                                        public static void Run() { }
                                    }

                                    [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                    public static class Patch
                                    {
                                        static void Prefix(Target __instance) { }
                                    }
                                    """;

        var staticDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(staticTarget);
        Assert.Contains(staticDiags, d => d.Id == "HARM004");

        const string wrongType = """
                                 using HarmonyLib;

                                 public class Target
                                 {
                                     public void Run() { }
                                 }

                                 [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                 public static class Patch
                                 {
                                     static void Prefix(string __instance) { }
                                 }
                                 """;

        var wrongDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(wrongType);
        Assert.Contains(wrongDiags, d => d.Id == "HARM004");

        const string validStructRef = """
                                      using HarmonyLib;

                                      public struct TargetStruct
                                      {
                                          public int Value;
                                          public void Bump() { Value++; }
                                      }

                                      [HarmonyPatch(typeof(TargetStruct), nameof(TargetStruct.Bump))]
                                      public static class StructPatch
                                      {
                                          static void Prefix(ref TargetStruct __instance) { }
                                      }
                                      """;

        var structDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(validStructRef);
        Assert.DoesNotContain(structDiags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HARM005_InvalidResultParameter_VoidAndWrongType()
    {
        const string voidTarget = """
                                  using HarmonyLib;

                                  public class Target
                                  {
                                      public void Run() { }
                                  }

                                  [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                  public static class Patch
                                  {
                                      static void Postfix(int __result) { }
                                  }
                                  """;

        var voidDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(voidTarget);
        Assert.Contains(voidDiags, d => d.Id == "HARM005");

        const string wrongType = """
                                 using HarmonyLib;

                                 public class Target
                                 {
                                     public int Compute() => 42;
                                 }

                                 [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                                 public static class Patch
                                 {
                                     static void Postfix(string __result) { }
                                 }
                                 """;

        var wrongDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(wrongType);
        Assert.Contains(wrongDiags, d => d.Id == "HARM005");
    }

    [Fact]
    public async Task HARM006_InvalidReturnTypes_PrefixPostfixFinalizer()
    {
        const string source = """
                              using System;
                              using HarmonyLib;

                              public class Target
                              {
                                  public int Compute() => 1;
                                  public void DoWork() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadPrefix
                              {
                                  static int Prefix() => 1;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.DoWork))]
                              public static class BadPostfixVoid
                              {
                                  static int Postfix() => 1;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadPostfixMismatch
                              {
                                  static string Postfix() => "nope";
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadFinalizer
                              {
                                  static int Finalizer(Exception __exception) => 0;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class GoodPatches
                              {
                                  static bool Prefix() => true;
                                  static int Postfix(int __result) => __result + 1;
                                  static Exception? Finalizer(Exception? __exception) => __exception;
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(4, diags.Count(d => d.Id == "HARM006"));
    }

    [Fact]
    public async Task HARM007_InvalidFieldAndOriginalParameter_AndValidSpecials()
    {
        const string badSource = """
                                 using HarmonyLib;

                                 public class Target
                                 {
                                     private int _count;
                                     public void Run(string name) { }
                                 }

                                 [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                 public static class Patch
                                 {
                                     static void Prefix(
                                         int ___missingField,
                                         string ____count,
                                         int name,
                                         int unknownParam)
                                     {
                                     }
                                 }
                                 """;

        var badDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(badSource);
        Assert.Equal(4, badDiags.Count(d => d.Id == "HARM007"));

        const string goodSource = """
                                  using System;
                                  using System.Reflection;
                                  using HarmonyLib;

                                  public class Target
                                  {
                                      private int _count;
                                      public int Run(string name, int value) => value + _count;
                                  }

                                  [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                  public static class GoodPatch
                                  {
                                      [HarmonyArgument("name", "aliasedName")]
                                      static void Prefix(
                                          Target __instance,
                                          object[] __args,
                                          MethodBase __originalMethod,
                                          out object __state,
                                          int ____count,
                                          string aliasedName,
                                          int __1)
                                      {
                                          __state = new object();
                                      }

                                      static void Postfix(
                                          ref int __result,
                                          object __state,
                                          bool __runOriginal,
                                          [HarmonyArgument("name")] string n)
                                      {
                                      }

                                      static void Finalizer(Exception? __exception) { }
                                  }
                                  """;

        var goodDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(goodSource);
        Assert.DoesNotContain(goodDiags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HARM008_MissingClassHarmonyPatchAttribute_ReportsWarning()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Run() { }
                              }

                              public static class UnmarkedPatch
                              {
                                  [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                                  [HarmonyPrefix]
                                  static void MyPrefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == "HARM008" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task GenericConstructedAndUnbound_PropertyGetterSetter_Constructors_NoFalsePositives()
    {
        const string source = """
                              using HarmonyLib;

                              public class Box<T>
                              {
                                  public T? Value { get; set; }
                                  public Box() { }
                                  public Box(T value) { Value = value; }
                                  static Box() { }
                                  public T Echo(T input) => input;
                              }

                              [HarmonyPatch(typeof(Box<int>), nameof(Box<int>.Echo))]
                              public static class ConstructedGenericPatch
                              {
                                  static void Postfix(Box<int> __instance, int input, ref int __result) { }
                              }

                              [HarmonyPatch(typeof(Box<>), "Echo")]
                              public static class UnboundGenericPatch
                              {
                                  static void Postfix(object __instance, object input, ref object __result) { }
                              }

                              [HarmonyPatch(typeof(Box<string>), nameof(Box<string>.Value), MethodType.Getter)]
                              public static class GetterPatch
                              {
                                  static void Postfix(string? __result) { }
                              }

                              [HarmonyPatch(typeof(Box<string>), nameof(Box<string>.Value), MethodType.Setter)]
                              public static class SetterPatch
                              {
                                  static void Prefix(string? value) { }
                              }

                              [HarmonyPatch(typeof(Box<int>), MethodType.Constructor, new[] { typeof(int) })]
                              public static class CtorPatch
                              {
                                  static void Postfix(Box<int> __instance, int value) { }
                              }

                              [HarmonyPatch(typeof(Box<int>), MethodType.StaticConstructor)]
                              public static class StaticCtorPatch
                              {
                                  static void Postfix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task SkipRules_NoFalsePositives()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Reflection;
                              using HarmonyLib;

                              public class Target
                              {
                                  public IEnumerable<int> EnumMethod() { yield break; }
                                  public void AsyncMethod() { }
                                  public void Real() { }
                              }

                              [HarmonyPatch]
                              public static class TargetMethodPatch
                              {
                                  static MethodBase TargetMethod() => typeof(Target).GetMethod(nameof(Target.Real))!;
                                  static void Prefix(int whatever) { }
                              }

                              [HarmonyPatch]
                              public static class TargetMethodsPatch
                              {
                                  static IEnumerable<MethodBase> TargetMethods() => System.Array.Empty<MethodBase>();
                                  static void Postfix(object anything) { }
                              }

                              [HarmonyPatch(typeof(Target), "DoesNotExist")]
                              public static class TranspilerPatch
                              {
                                  [HarmonyTranspiler]
                                  static IEnumerable<object> Transpile(IEnumerable<object> instructions) => instructions;
                              }

                              [HarmonyPatch(typeof(Target), "DoesNotExist")]
                              public static class ReversePatchClass
                              {
                                  [HarmonyReversePatch]
                                  static void Stub() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.EnumMethod), MethodType.Enumerator)]
                              public static class EnumeratorPatch
                              {
                                  static void Postfix(int anything) { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.AsyncMethod), MethodType.Async)]
                              public static class AsyncPatch
                              {
                                  static void Postfix(int anything) { }
                              }

                              [HarmonyPatch(typeof(Target), "MissingOptional")]
                              [HarmonyOptional]
                              public static class OptionalPatch
                              {
                                  static void Prefix(int anything) { }
                              }

                              [HarmonyPatch(typeof(Target), "MissingInfix")]
                              public static class UnknownAttrPatch
                              {
                                  [HarmonyInfix]
                                  static void Prefix(int anything) { }
                              }

                              [HarmonyPatch("Some.External.Type", "DynamicMethod")]
                              public static class UnresolvedTypeNamePatch
                              {
                                  static void Prefix(int anything) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.DoesNotContain(diags,
            d => d.Severity == DiagnosticSeverity.Error || d.Severity == DiagnosticSeverity.Warning);
    }
}