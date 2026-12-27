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
        Assert.Contains(diags, d => d is { Id: "HARM001", Severity: DiagnosticSeverity.Error });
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
        Assert.Contains(ambDiags, d => d is { Id: "HARM002", Severity: DiagnosticSeverity.Error });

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
        Assert.Contains(diags, d => d is { Id: "HARM003", Severity: DiagnosticSeverity.Error });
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
    public async Task HARM001_ExplicitEmptyOrWhitespaceMethodName_ReportsError_OmittedSkips()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public int Value { get; set; }
                                  public void Run() { }
                              }

                              [HarmonyPatch(typeof(Target), "")]
                              public static class EmptyNormalPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), "   ")]
                              public static class WhitespaceNormalPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), "", MethodType.Getter)]
                              public static class EmptyGetterPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), "  ", MethodType.Setter)]
                              public static class WhitespaceSetterPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), "", MethodType.Enumerator)]
                              public static class EmptyEnumeratorPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target), "   ", MethodType.Async)]
                              public static class WhitespaceAsyncPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(Target))]
                              public static class OmittedMethodNamePatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm001 = diags.Where(d => d is { Id: "HARM001", Severity: DiagnosticSeverity.Error }).ToList();
        Assert.Equal(6, harm001.Count);
        Assert.All(harm001, d =>
        {
            var spanText = source.Substring(d.Location.SourceSpan.Start, d.Location.SourceSpan.Length);
            Assert.StartsWith("\"", spanText);
            Assert.EndsWith("\"", spanText);
        });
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
    public async Task HARM006_PassThroughPostfixAndHarm007_AndAllHookReturnTypes()
    {
        const string source = """
                              using System;
                              using System.Collections;
                              using System.Collections.Generic;
                              using System.Reflection;
                              using HarmonyLib;

                              public class BaseResult { }
                              public class DerivedResult : BaseResult { }

                              public class Target
                              {
                                  public IEnumerator GetItems() { yield break; }
                                  public BaseResult GetBase() => new BaseResult();
                                  public DerivedResult GetDerived() => new DerivedResult();
                                  public int Compute() => 1;
                                  public void DoWork() { }
                              }

                              // Valid pass-through postfixes with arbitrary param 0 names (no HARM006, no HARM007)
                              [HarmonyPatch(typeof(Target), nameof(Target.GetItems))]
                              public static class ValidEnumeratorPassThrough
                              {
                                  static IEnumerator Postfix(IEnumerator values) => values;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.GetBase))]
                              public static class ValidDerivedPassThrough
                              {
                                  static DerivedResult Postfix(DerivedResult item) => item;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.GetDerived))]
                              public static class ValidBasePassThrough
                              {
                                  static BaseResult Postfix(BaseResult item) => item;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.GetItems), MethodType.Enumerator)]
                              public static class ValidDynamicEnumeratorPassThrough
                              {
                                  static IEnumerator Postfix(IEnumerator values) => values;
                              }

                              // Invalid pass-through postfixes
                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadPassThroughMissingParam
                              {
                                  static int Postfix() => 1;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadPassThroughRefParam
                              {
                                  static int Postfix(ref int values) => values;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadPassThroughIncompatibleType
                              {
                                  static string Postfix(string values) => values;
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.DoWork))]
                              public static class BadPassThroughVoidTarget
                              {
                                  static int Postfix(int values) => values;
                              }

                              // Pass-through param 0 valid, param 1 still triggers HARM007
                              [HarmonyPatch(typeof(Target), nameof(Target.GetItems))]
                              public static class PassThroughWithBadSecondParam
                              {
                                  static IEnumerator Postfix(IEnumerator values, int unknownArg) => values;
                              }

                              // Valid dynamic/hook return types
                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class ValidHooksAndTranspiler
                              {
                                  [HarmonyTranspiler]
                                  static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions) => instructions;

                                  [HarmonyILManipulator]
                                  static void Manipulate() { }

                                  [HarmonyPrepare]
                                  static bool ShouldPatch() => true;

                                  [HarmonyPrepare]
                                  static void PrepareVoid() { }

                                  [HarmonyTargetMethod]
                                  static MethodInfo GetTarget() => typeof(Target).GetMethod(nameof(Target.Compute))!;

                                  [HarmonyTargetMethods]
                                  static IEnumerable<MethodInfo> GetTargets() => Array.Empty<MethodInfo>();

                                  [HarmonyFinalizer]
                                  static InvalidOperationException? Finish(Exception? __exception) => null;
                              }

                              // Invalid hook & transpiler & finalizer return types
                              [HarmonyPatch(typeof(Target), nameof(Target.Compute))]
                              public static class BadHooksAndTranspiler
                              {
                                  [HarmonyTranspiler]
                                  static IEnumerable<object> BadTranspile(IEnumerable<object> instructions) => instructions;

                                  [HarmonyILManipulator]
                                  static bool BadManipulate() => true;

                                  [HarmonyPrepare]
                                  static int BadPrepare() => 1;

                                  [HarmonyTargetMethod]
                                  static object BadTargetMethod() => new object();

                                  [HarmonyTargetMethods]
                                  static IEnumerable<object> BadTargetMethods() => Array.Empty<object>();

                                  [HarmonyFinalizer]
                                  static bool BadFinalizer() => true;
                              }

                              // Conventional hook names on [HarmonyPatch] class
                              [HarmonyPatch]
                              public static class BadConventionalHooks
                              {
                                  static string Prepare() => "bad";
                                  static void TargetMethod() { }
                                  static MethodBase TargetMethods() => typeof(Target).GetMethod(nameof(Target.Compute))!;
                                  static int ILManipulator() => 0;
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm006 = diags.Where(d => d.Id == "HARM006").ToList();
        var harm007 = diags.Where(d => d.Id == "HARM007").ToList();

        Assert.Equal(14, harm006.Count);
        Assert.Equal(4, harm007.Count);
        Assert.Contains(harm007, d => d.GetMessage().Contains("unknownArg"));
        Assert.DoesNotContain(harm007, d => d.GetMessage().Contains("Parameter 'item'"));
        Assert.DoesNotContain(harm007,
            d => d.GetMessage().Contains("target 'GetItems'") && d.GetMessage().Contains("values"));
        Assert.DoesNotContain(diags, d => d.Id == "HARM005");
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
        Assert.Contains(diags, d => d is { Id: "HARM008", Severity: DiagnosticSeverity.Warning });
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
                                  static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions) => instructions;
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
        Assert.DoesNotContain(diags, d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task HARM008_ReportsOnceForPatchAndHookAttributes_IncludingNestedClass()
    {
        const string source = """
                              using HarmonyLib;

                              public class Outer
                              {
                                  public class NestedUnmarked
                                  {
                                      [HarmonyPostfix]
                                      static void OnPostfix() { }

                                      [HarmonyPrepare]
                                      static bool Prep() => true;
                                  }
                              }

                              public static class ReversePatchUnmarked
                              {
                                  [HarmonyReversePatch]
                                  static void Stub() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm008 = diags.Where(d => d.Id == "HARM008").ToArray();
        Assert.Equal(2, harm008.Length);
        Assert.All(harm008, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Contains(harm008, d => d.GetMessage().Contains("NestedUnmarked"));
        Assert.Contains(harm008, d => d.GetMessage().Contains("ReversePatchUnmarked"));
    }

    [Fact]
    public async Task HARM008_SkippedForPatchCategory_PatchAll_AbstractClass_AndConventionalNames()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Run() { }
                              }

                              [HarmonyPatch(typeof(Target), nameof(Target.Run))]
                              public static class WithPatchAttr
                              {
                                  [HarmonyPostfix]
                                  static void MyPostfix() { }
                              }

                              [HarmonyPatchCategory("cat")]
                              public static class WithCategoryAttr
                              {
                                  [HarmonyPostfix]
                                  static void MyPostfix() { }
                              }

                              [HarmonyPatchAll]
                              public static class WithPatchAllAttr
                              {
                                  [HarmonyPostfix]
                                  static void MyPostfix() { }
                              }

                              public abstract class AbstractBasePatch
                              {
                                  [HarmonyPrefix]
                                  static void MyPrefix() { }
                              }

                              public class PlainHelper
                              {
                                  static void Postfix() { }
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, includePatchCategory: true);
        Assert.DoesNotContain(diags, d => d.Id == "HARM008");
    }

    [Fact]
    public async Task HARM011_DuplicateMethodNameOnSameMethod_ReportsWarningOnSecondAttribute()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Foo() { }
                                  public void Bar() { }
                              }

                              [HarmonyPatch(typeof(Target))]
                              public static class DupMethodNamePatch
                              {
                                  [HarmonyPatch("Foo")]
                                  [HarmonyPatch("Bar")]
                                  [HarmonyPrefix]
                                  static void MyPrefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm011 = Assert.Single(diags.Where(d => d.Id == "HARM011"));
        Assert.Equal(DiagnosticSeverity.Warning, harm011.Severity);
        Assert.Contains("method name", harm011.GetMessage());
        Assert.Contains("MyPrefix", harm011.GetMessage());

        var lineSpan = harm011.Location.GetLineSpan();
        var lineText = source.Split('\n')[lineSpan.StartLinePosition.Line];
        Assert.Contains("HarmonyPatch(\"Bar\")", lineText);
    }

    [Fact]
    public async Task HARM011_DuplicateDeclaringType_MethodType_AndArgumentTypes_ReportsWarnings()
    {
        const string source = """
                              using HarmonyLib;

                              public class TargetA
                              {
                                  public void Run(int x) { }
                                  public int Value { get; set; }
                              }

                              public class TargetB
                              {
                                  public void Run(int x) { }
                              }

                              [HarmonyPatch(typeof(TargetA))]
                              [HarmonyPatch(typeof(TargetB))]
                              public static class DupDeclaringTypePatch
                              {
                                  [HarmonyPatch("Run")]
                                  [HarmonyPrefix]
                                  static void Prefix(int x) { }
                              }

                              [HarmonyPatch(typeof(TargetA), "Value")]
                              [HarmonyPatch(MethodType.Getter)]
                              [HarmonyPatch(MethodType.Setter)]
                              public static class DupMethodTypePatch
                              {
                                  [HarmonyPrefix]
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(TargetA), "Run")]
                              [HarmonyPatch(new[] { typeof(int) })]
                              [HarmonyPatch(new[] { typeof(string) })]
                              public static class DupArgTypesPatch
                              {
                                  [HarmonyPrefix]
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm011 = diags.Where(d => d.Id == "HARM011").ToArray();
        Assert.Equal(3, harm011.Length);
        Assert.All(harm011, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Contains(harm011,
            d => d.GetMessage().Contains("declaring type") && d.GetMessage().Contains("DupDeclaringTypePatch"));
        Assert.Contains(harm011,
            d => d.GetMessage().Contains("method type") && d.GetMessage().Contains("DupMethodTypePatch"));
        Assert.Contains(harm011,
            d => d.GetMessage().Contains("argument types") && d.GetMessage().Contains("DupArgTypesPatch"));
    }

    [Fact]
    public async Task HARM011_SplitNonOverlappingAttributes_AndMethodOverrideOfClass_NoDiagnostic()
    {
        const string source = """
                              using HarmonyLib;

                              public class TargetA
                              {
                                  public void Foo(int x) { }
                                  public void Bar() { }
                                  public int Prop { get; }
                              }

                              [HarmonyPatch(typeof(TargetA))]
                              [HarmonyPatch("Foo")]
                              [HarmonyPatch(new[] { typeof(int) })]
                              public static class SplitValidPatch
                              {
                                  [HarmonyPrefix]
                                  static void Prefix(int x) { }
                              }

                              [HarmonyPatch(typeof(TargetA), "Foo")]
                              public static class MethodOverridePatch
                              {
                                  [HarmonyPatch("Bar")]
                                  [HarmonyPrefix]
                                  static void Prefix() { }
                              }

                              [HarmonyPatch("TargetA", "Prop")]
                              [HarmonyPatch(MethodType.Getter)]
                              public static class TypeNameWithDefaultedMethodTypePatch
                              {
                                  [HarmonyPostfix]
                                  static void Postfix(int __result) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.DoesNotContain(diags, d => d.Id == "HARM011");
    }

    [Fact]
    public async Task PointerArgumentVariation_MatchesMethodAndPropertySignatures()
    {
        const string source = """
                              using HarmonyLib;

                              public unsafe class PointerTarget
                              {
                                  public void Foo(int* value) { }
                                  public void Foo(int value) { }
                                  public int* Prop { get; set; }
                              }

                              [HarmonyPatch(typeof(PointerTarget), nameof(PointerTarget.Foo), new[] { typeof(int) }, new[] { ArgumentType.Pointer })]
                              public static class PointedAtMatchingPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch]
                              public unsafe static class PointerTypeMatchingPatch
                              {
                                  [HarmonyPatch(typeof(PointerTarget), nameof(PointerTarget.Foo), new[] { typeof(int*) }, new[] { ArgumentType.Pointer })]
                                  [HarmonyPrefix]
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(PointerTarget), nameof(PointerTarget.Prop))]
                              [HarmonyPatch(MethodType.Setter)]
                              [HarmonyPatch(new[] { typeof(int) }, new[] { ArgumentType.Pointer })]
                              public static class PointerPropertyPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(PointerTarget), nameof(PointerTarget.Foo), new[] { typeof(string) }, new[] { ArgumentType.Pointer })]
                              public static class PointerMismatchPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var errors = diags.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        var mismatch = Assert.Single(errors);
        Assert.Equal("HARM001", mismatch.Id);
    }

    [Fact]
    public async Task NamedArgumentTypesAndVariations_ResolveOverloads_AndUnresolvableSkipValidation()
    {
        const string source = """
                              using HarmonyLib;

                              public class NamedArgTarget
                              {
                                  public void Compute(int value) { }
                                  public void Compute(string value) { }
                                  public void Update(int value) { }
                                  public void Update(ref int value) { }
                                  public void Single() { }
                              }

                              [HarmonyPatch(typeof(NamedArgTarget), nameof(NamedArgTarget.Compute), argumentTypes = new[] { typeof(string) })]
                              public static class NamedArgumentTypesPatch
                              {
                                  static void Prefix(string value) { }
                              }

                              [HarmonyPatch(typeof(NamedArgTarget), nameof(NamedArgTarget.Update), argumentTypes = new[] { typeof(int) }, argumentVariations = new[] { ArgumentType.Ref })]
                              public static class NamedArgumentVariationsPatch
                              {
                                  static void Prefix(ref int value) { }
                              }

                              [HarmonyPatch(typeof(NamedArgTarget), nameof(NamedArgTarget.Single), argumentTypes = null, argumentVariations = null)]
                              public static class NullNamedArgumentsPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(NamedArgTarget), "MissingNamedTypes", argumentTypes = new[] { typeof(int), typeof(MissingType) })]
                              public static class UnresolvableNamedArgumentTypesPatch
                              {
                                  static void Prefix(int unknown) { }
                              }

                              [HarmonyPatch(typeof(NamedArgTarget), "MissingNamedVariations", argumentTypes = new[] { typeof(int) }, argumentVariations = new[] { ArgumentType.Ref, (ArgumentType)MissingConstant })]
                              public static class UnresolvableNamedArgumentVariationsPatch
                              {
                                  static void Prefix(int unknown) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task HarmonyArgument_IntegerIndexAndClassLevelAliases_ResolveOriginalParameters()
    {
        const string source = """
                              using HarmonyLib;

                              public class ArgumentTarget
                              {
                                  public void Run(string name, int value, bool flag) { }
                              }

                              [HarmonyPatch(typeof(ArgumentTarget), nameof(ArgumentTarget.Run))]
                              public static class ParameterIndexPatch
                              {
                                  static void Prefix(
                                      [HarmonyArgument(0)] string first,
                                      [HarmonyArgument(1, "aliasedValue")] int aliasedValue)
                                  {
                                  }
                              }

                              [HarmonyPatch(typeof(ArgumentTarget), nameof(ArgumentTarget.Run))]
                              public static class MethodIndexAliasPatch
                              {
                                  [HarmonyArgument(2, "renamedFlag")]
                                  static void Prefix(bool renamedFlag) { }
                              }

                              [HarmonyPatch(typeof(ArgumentTarget), nameof(ArgumentTarget.Run))]
                              [HarmonyArgument("name", "classAliasedName")]
                              [HarmonyArgument(1, "classAliasedValue")]
                              public static class ClassLevelAliasPatch
                              {
                                  static void Prefix(string classAliasedName, int classAliasedValue) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }
}