using System.Linq;
using System.Threading.Tasks;
using HarmonyAnalyzer.CodeFixes;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class ExternalMetadataFallbackTests
{
    private const string CoreExternalLibSource = """
                                                 using System;

                                                 namespace ExternalGame
                                                 {
                                                     public class TextWidget
                                                     {
                                                         private int _pivotVersion;
                                                         private static int _globalCount;

                                                         private TextWidget(int seed)
                                                         {
                                                             _pivotVersion = seed;
                                                         }

                                                         private int SecretProp
                                                         {
                                                             get => _pivotVersion;
                                                             set => _pivotVersion = value;
                                                         }

                                                         private void UpdateSubObjectPivot()
                                                         {
                                                             _pivotVersion++;
                                                         }

                                                         private static void StaticReset()
                                                         {
                                                             _globalCount = 0;
                                                         }

                                                         private int ComputeScore(int bonus, ref string tag, out bool flag)
                                                         {
                                                             tag = tag + "_ok";
                                                             flag = bonus > 0;
                                                             return _pivotVersion + bonus;
                                                         }

                                                         private void OverloadedSecret(int amount) { }
                                                         private void OverloadedSecret(ref int amount) { }
                                                         private void OverloadedSecret(out string label) { label = ""; }
                                                         private void OverloadedSecret(string label, int count) { }

                                                         internal void InternalHelper(int delta)
                                                         {
                                                             _pivotVersion += delta;
                                                         }
                                                     }
                                                 }
                                                 """;

    [Fact]
    public async Task ExternalPrivateMethodPropertyAndCtor_ResolveWithoutHarm001OrHarm009()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              [HarmonyPatch(typeof(TextWidget), "UpdateSubObjectPivot")]
                              public static class PivotPatch
                              {
                                  static void Prefix(TextWidget __instance) { }
                              }

                              [HarmonyPatch(typeof(TextWidget), "InternalHelper")]
                              public static class InternalPatch
                              {
                                  static void Prefix(TextWidget __instance, int delta) { }
                              }

                              [HarmonyPatch(typeof(TextWidget), "SecretProp", MethodType.Getter)]
                              public static class GetterPatch
                              {
                                  static void Postfix(TextWidget __instance, ref int __result) { }
                              }

                              [HarmonyPatch(typeof(TextWidget), "SecretProp", MethodType.Setter)]
                              public static class SetterPatch
                              {
                                  static void Prefix(TextWidget __instance, int value) { }
                              }

                              [HarmonyPatch(typeof(TextWidget), MethodType.Constructor, new[] { typeof(int) })]
                              public static class CtorPatch
                              {
                                  static void Postfix(TextWidget __instance, int seed) { }
                              }
                              """;

        // Confirm MetadataImportOptions.Public genuinely hides private members from Roslyn symbols.
        var comp = AnalyzerTestHelper.CreateCompilation(source, additionalReferences: [extRef]);
        Assert.Equal(MetadataImportOptions.Public, comp.Options.MetadataImportOptions);
        var widgetType = comp.GetTypeByMetadataName("ExternalGame.TextWidget");
        Assert.NotNull(widgetType);
        Assert.Empty(widgetType.GetMembers("UpdateSubObjectPivot"));
        Assert.Empty(widgetType.GetMembers("InternalHelper"));
        Assert.Empty(widgetType.GetMembers("SecretProp"));

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);
        Assert.DoesNotContain(diags, d => d.Id is "HARM001" or "HARM009");
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ExternalMisspelledMethodName_FiresHarm001Error()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              [HarmonyPatch(typeof(TextWidget), "UpdateSubObjectPivo")]
                              public static class TypoPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);
        Assert.Contains(diags, d => d is { Id: "HARM001", Severity: DiagnosticSeverity.Error });
    }

    [Fact]
    public async Task ExternalOverloadedPrivateMethod_ReportsHarm002AndResolvesWithTypeArrayAndArgumentType()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string ambiguous = """
                                 using HarmonyLib;
                                 using ExternalGame;

                                 [HarmonyPatch(typeof(TextWidget), "OverloadedSecret")]
                                 public static class AmbiguousPatch
                                 {
                                     static void Prefix() { }
                                 }
                                 """;

        var ambDiags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(ambiguous, additionalReferences: [extRef]);
        Assert.Contains(ambDiags, d => d is { Id: "HARM002", Severity: DiagnosticSeverity.Error });

        const string disambiguated = """
                                     using HarmonyLib;
                                     using ExternalGame;

                                     [HarmonyPatch(typeof(TextWidget), "OverloadedSecret", new[] { typeof(int) }, new[] { ArgumentType.Ref })]
                                     public static class RefPatch
                                     {
                                         static void Prefix(TextWidget __instance, ref int amount) { }
                                     }

                                     [HarmonyPatch(typeof(TextWidget), "OverloadedSecret", new[] { typeof(string) }, new[] { ArgumentType.Out })]
                                     public static class OutPatch
                                     {
                                         static void Postfix(TextWidget __instance, out string label)
                                         {
                                             label = "ok";
                                         }
                                     }

                                     [HarmonyPatch(typeof(TextWidget), "OverloadedSecret", new[] { typeof(int) }, new[] { ArgumentType.Normal })]
                                     public static class NormalPatch
                                     {
                                         static void Prefix(TextWidget __instance, int amount) { }
                                     }
                                     """;

        var okDiags =
            await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(disambiguated, additionalReferences: [extRef]);
        Assert.DoesNotContain(okDiags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task InheritedPrivateMethodAcrossTwoExternalAssemblies_ResolvesCleanly()
    {
        const string baseLibSource = """
                                     namespace BaseLib
                                     {
                                         public class GenericBase<T>
                                         {
                                             private T _lastValue = default!;
                                             private T ProcessItem(T input)
                                             {
                                                 _lastValue = input;
                                                 return input;
                                             }
                                         }
                                     }
                                     """;

        const string derivedLibSource = """
                                        using BaseLib;

                                        namespace DerivedLib
                                        {
                                            public class StringDerived : GenericBase<string>
                                            {
                                            }
                                        }
                                        """;

        var baseRef = AnalyzerTestHelper.CompileExternalAssembly(baseLibSource, "BaseLib");
        var derivedRef = AnalyzerTestHelper.CompileExternalAssembly(derivedLibSource, "DerivedLib", [baseRef]);

        const string source = """
                              using HarmonyLib;
                              using DerivedLib;

                              [HarmonyPatch(typeof(StringDerived), "ProcessItem")]
                              public static class InheritedPrivatePatch
                              {
                                  static void Postfix(StringDerived __instance, string input, ref string __result, string ____lastValue) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source,
            additionalReferences: [baseRef, derivedRef]);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(diags, d => d.Id == "HARM009");
    }

    [Fact]
    public async Task Harm004_Harm005_Harm007_ValidateAgainstExternalPrivateMembers()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              // HARM004: __instance on static private
                              [HarmonyPatch(typeof(TextWidget), "StaticReset")]
                              public static class StaticInstanceBadPatch
                              {
                                  static void Prefix(TextWidget __instance) { }
                              }

                              // HARM005: __result on void private
                              [HarmonyPatch(typeof(TextWidget), "UpdateSubObjectPivot")]
                              public static class VoidResultBadPatch
                              {
                                  static void Postfix(int __result) { }
                              }

                              // HARM005: __result type mismatch on private returning int
                              [HarmonyPatch(typeof(TextWidget), "ComputeScore")]
                              public static class ResultTypeMismatchBadPatch
                              {
                                  static void Postfix(string __result) { }
                              }

                              // HARM007: wrong param name, wrong param type, valid/invalid ___privateField
                              [HarmonyPatch(typeof(TextWidget), "ComputeScore")]
                              public static class InjectedParamsMixedPatch
                              {
                                  static void Postfix(
                                      TextWidget __instance,
                                      ref int __result,
                                      int bonus,
                                      string wrongName,
                                      ref int tag,
                                      int ____pivotVersion,
                                      string ____pivotVersion_bad,
                                      int ____doesNotExist)
                                  {
                                  }
                              }

                              // Valid private field injection (static field on static method)
                              [HarmonyPatch(typeof(TextWidget), "StaticReset")]
                              public static class ValidStaticFieldPatch
                              {
                                  static void Prefix(int ____globalCount) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);

        Assert.Contains(diags, d => d.Id == "HARM004" && d.GetMessage().Contains("StaticReset"));
        Assert.Contains(diags, d => d.Id == "HARM005" && d.GetMessage().Contains("UpdateSubObjectPivot"));
        Assert.Contains(diags, d => d.Id == "HARM005" && d.GetMessage().Contains("string"));
        Assert.Contains(diags, d => d.Id == "HARM007" && d.GetMessage().Contains("wrongName"));
        Assert.Contains(diags, d => d.Id == "HARM007" && d.GetMessage().Contains("tag"));
        Assert.Contains(diags, d => d.Id == "HARM007" && d.GetMessage().Contains("doesNotExist"));

        // Valid ___pivotVersion and ____globalCount must NOT trigger errors.
        Assert.DoesNotContain(diags, d => d.Id == "HARM007" && d.GetMessage().Contains("____pivotVersion'"));
        Assert.DoesNotContain(diags, d => d.Id == "HARM007" && d.GetMessage().Contains("_globalCount"));
    }

    [Fact]
    public async Task Harm007_DetectsTypeMismatchOnExternalPrivateField()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              [HarmonyPatch(typeof(TextWidget), "ComputeScore")]
                              public static class FieldTypeMismatchPatch
                              {
                                  static void Postfix(TextWidget __instance, string ____pivotVersion) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);

        var diag = Assert.Single(diags, d => d.Id == "HARM007");
        Assert.Contains("____pivotVersion", diag.GetMessage());
        Assert.Contains("does not match field type", diag.GetMessage());
    }

    [Fact]
    public async Task ExplicitBlankGetterSetterMethodName_ReturnsHarm001NotFound()
    {
        const string source = """
                              using HarmonyLib;

                              public class IndexerTarget
                              {
                                  public int this[int index]
                                  {
                                      get => index;
                                      set { }
                                  }
                              }

                              [HarmonyPatch(typeof(IndexerTarget), "", MethodType.Getter)]
                              public static class BlankGetterPatch
                              {
                                  static void Prefix() { }
                              }

                              [HarmonyPatch(typeof(IndexerTarget), "", MethodType.Setter)]
                              public static class BlankSetterPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm001 = diags.Where(d => d.Id == "HARM001").ToList();
        Assert.Equal(2, harm001.Count);
    }

    [Fact]
    public async Task ExternalMixedPublicAndPrivateOverloads_SkipsRawMetadataFallback()
    {
        const string mixedLibSource = """
                                      namespace ExternalMixed
                                      {
                                          public class MixedWidget
                                          {
                                              public MixedWidget() { }
                                              private MixedWidget(int secretSeed) { }

                                              public void Work() { }
                                              private void Work(int secretArg) { }
                                          }
                                      }
                                      """;

        var extRef = AnalyzerTestHelper.CompileExternalAssembly(mixedLibSource, "ExternalMixed");

        const string source = """
                              using HarmonyLib;
                              using ExternalMixed;

                              [HarmonyPatch(typeof(MixedWidget), "Work", new[] { typeof(int) })]
                              public static class PrivateMethodOverloadPatch
                              {
                                  static void Prefix(MixedWidget __instance, int secretArg) { }
                              }

                              [HarmonyPatch(typeof(MixedWidget), MethodType.Constructor, new[] { typeof(int) })]
                              public static class PrivateCtorOverloadPatch
                              {
                                  static void Postfix(MixedWidget __instance, int secretSeed) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);
        var harm001 = diags.Where(d => d.Id == "HARM001").ToList();
        Assert.Equal(2, harm001.Count);
    }

    [Fact]
    public async Task CodeRefactoring_InjectsInstanceResultAndRealNamedParamsFromExternalPrivateMethod()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              [HarmonyPatch(typeof(TextWidget), "ComputeScore")]
                              public static class ScorePatch
                              {
                                  static void Postfix($$) { }
                              }
                              """;

        var provider = new AddHarmonyParameterCodeRefactoringProvider();
        var actions =
            await AnalyzerTestHelper.GetCodeRefactoringsAsync(source, provider, additionalReferences: [extRef]);

        Assert.Contains(actions, a => a.Title == "Add all missing target parameters");
        Assert.Contains(actions, a => a.Title == "Add 'TextWidget __instance'");
        Assert.Contains(actions, a => a.Title == "Add 'ref int __result'");

        var updated = await AnalyzerTestHelper.ApplyCodeRefactoringAsync(
            source,
            provider,
            actionTitle: "Add all missing target parameters",
            additionalReferences: [extRef]);

        Assert.Contains(
            "static void Postfix(TextWidget __instance, ref int __result, int bonus, ref string tag, out bool flag)",
            updated);
    }

    [Fact]
    public async Task StrippedReferenceAssembly_DoesNotFalsePositiveHarm001OrHarm007()
    {
        const string refAsmSource = """
                                    using System.Runtime.CompilerServices;

                                    [assembly: ReferenceAssembly]

                                    namespace StrippedLib
                                    {
                                        public class StrippedWidget
                                        {
                                            public void PublicStub() { }
                                        }
                                    }
                                    """;

        var strippedRef = AnalyzerTestHelper.CompileExternalAssembly(refAsmSource, "StrippedLib");

        const string source = """
                              using HarmonyLib;
                              using StrippedLib;

                              [HarmonyPatch(typeof(StrippedWidget), "PrivateMethodStrippedFromRef")]
                              public static class StrippedTargetPatch
                              {
                                  static void Prefix(StrippedWidget __instance) { }
                              }

                              [HarmonyPatch(typeof(StrippedWidget), nameof(StrippedWidget.PublicStub))]
                              public static class StrippedFieldPatch
                              {
                                  static void Prefix(StrippedWidget __instance, int ____strippedPrivateField) { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [strippedRef]);
        Assert.DoesNotContain(diags, d => d.Id == "HARM001");
        Assert.DoesNotContain(diags, d => d.Id == "HARM007");
    }

    [Fact]
    public void SourceGenerator_EmitsStringLiteralAccessToolsCalls_ForExternalPrivateTargets()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");

        const string source = """
                              using HarmonyLib;
                              using ExternalGame;

                              [HarmonyPatch(typeof(TextWidget), "UpdateSubObjectPivot")]
                              public static class PivotPatch
                              {
                                  static void Prefix(TextWidget __instance) { }
                              }

                              [HarmonyPatch(typeof(TextWidget), "OverloadedSecret", new[] { typeof(int) }, new[] { ArgumentType.Ref })]
                              public static class OverloadedRefPatch
                              {
                                  static void Prefix(TextWidget __instance, ref int amount) { }
                              }

                              public static class Entry
                              {
                                  public static void Init()
                                  {
                                      new Harmony("test.id").PatchAllGenerated();
                                  }
                              }
                              """;

        var (generated, genDiags, outDiags) =
            AnalyzerTestHelper.RunSourceGenerator(source, additionalReferences: [extRef]);

        Assert.NotNull(generated);
        Assert.Empty(genDiags);
        Assert.Empty(outDiags);

        Assert.Contains("AccessTools.Method(typeof(global::ExternalGame.TextWidget), \"UpdateSubObjectPivot\")",
            generated);
        Assert.Contains(
            "AccessTools.Method(typeof(global::ExternalGame.TextWidget), \"OverloadedSecret\", new global::System.Type[] { typeof(int).MakeByRefType() })",
            generated);
        Assert.DoesNotContain("nameof(global::ExternalGame.TextWidget.UpdateSubObjectPivot)", generated);
        Assert.DoesNotContain("nameof(global::ExternalGame.TextWidget.OverloadedSecret)", generated);
    }

    [Fact]
    public async Task Harm010_ExternalPrivatePropertyAndMethod_DetectsAndFixesBidirectionally()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(CoreExternalLibSource, "ExternalGame");
        var provider = new FixMethodTypeCodeFixProvider();

        // 1. Private read-write property without MethodType
        const string propSource = """
                                  using HarmonyLib;
                                  using ExternalGame;

                                  [HarmonyPatch(typeof(TextWidget), "SecretProp")]
                                  public static class PropPatch
                                  {
                                      static void Prefix() { }
                                  }
                                  """;

        var propDiags =
            await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(propSource, additionalReferences: [extRef]);
        Assert.Single(propDiags, d => d is { Id: "HARM010", Severity: DiagnosticSeverity.Error });
        Assert.DoesNotContain(propDiags, d => d.Id == "HARM001");

        var (propActions, _) =
            await AnalyzerTestHelper.GetCodeActionsAsync(propSource, "HARM010", provider,
                additionalReferences: [extRef]);
        Assert.Equal(new[] { "Add 'MethodType.Getter'", "Add 'MethodType.Setter'" },
            propActions.Select(a => a.Title).ToArray());

        var fixedProp = await AnalyzerTestHelper.ApplyCodeFixAsync(
            propSource,
            "HARM010",
            provider,
            actionTitle: "Add 'MethodType.Getter'",
            additionalReferences: [extRef]);
        Assert.Contains("[HarmonyPatch(typeof(TextWidget), \"SecretProp\", MethodType.Getter)]", fixedProp);

        // 2. Private method with MethodType.Getter
        const string methodSource = """
                                    using HarmonyLib;
                                    using ExternalGame;

                                    [HarmonyPatch(typeof(TextWidget), "UpdateSubObjectPivot", MethodType.Getter)]
                                    public static class MethodPatch
                                    {
                                        static void Prefix() { }
                                    }
                                    """;

        var methodDiags =
            await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(methodSource, additionalReferences: [extRef]);
        Assert.Single(methodDiags, d => d is { Id: "HARM010", Severity: DiagnosticSeverity.Error });
        Assert.DoesNotContain(methodDiags, d => d.Id == "HARM001");

        var (methodActions, _) =
            await AnalyzerTestHelper.GetCodeActionsAsync(methodSource, "HARM010", provider,
                additionalReferences: [extRef]);
        Assert.Equal("Remove 'MethodType.Getter'", Assert.Single(methodActions).Title);

        var fixedMethod = await AnalyzerTestHelper.ApplyCodeFixAsync(
            methodSource,
            "HARM010",
            provider,
            additionalReferences: [extRef]);
        Assert.Contains("[HarmonyPatch(typeof(TextWidget), \"UpdateSubObjectPivot\")]", fixedMethod);
    }

    [Fact]
    public async Task Harm010_ExternalPublicGetterPrivateSetter_DetectsBothAccessors()
    {
        const string mixedSource = """
                                   namespace MixedLib
                                   {
                                       public class MixedWidget
                                       {
                                           public int Count { get; private set; }
                                       }
                                   }
                                   """;

        var extRef = AnalyzerTestHelper.CompileExternalAssembly(mixedSource, "MixedLib");
        var provider = new FixMethodTypeCodeFixProvider();

        const string source = """
                              using HarmonyLib;
                              using MixedLib;

                              [HarmonyPatch(typeof(MixedWidget), "Count")]
                              public static class MixedPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);
        Assert.Single(diags, d => d.Id == "HARM010");

        var (actions, _) =
            await AnalyzerTestHelper.GetCodeActionsAsync(source, "HARM010", provider, additionalReferences: [extRef]);
        Assert.Equal(new[] { "Add 'MethodType.Getter'", "Add 'MethodType.Setter'" },
            actions.Select(a => a.Title).ToArray());
    }

    [Fact]
    public async Task ExternalPrivateStaticCtor_Indexer_AndComplexSignatures_ResolveCleanly()
    {
        const string advancedSource = """
                                      using System.Collections.Generic;

                                      namespace AdvancedLib
                                      {
                                          public class AdvancedWidget
                                          {
                                              private static readonly int DefaultSeed;
                                              private readonly int[] _items = new int[4];

                                              static AdvancedWidget()
                                              {
                                                  DefaultSeed = 7;
                                              }

                                              private int this[int index]
                                              {
                                                  get => _items[index];
                                                  set => _items[index] = value;
                                              }

                                              private bool TryProcess(in int input, out int output, List<string> tags, int[] buffer)
                                              {
                                                  output = input + DefaultSeed + tags.Count + buffer.Length;
                                                  return true;
                                              }
                                          }
                                      }
                                      """;

        var extRef = AnalyzerTestHelper.CompileExternalAssembly(advancedSource, "AdvancedLib");

        const string source = """
                              using System.Collections.Generic;
                              using HarmonyLib;
                              using AdvancedLib;

                              [HarmonyPatch(typeof(AdvancedWidget), MethodType.StaticConstructor)]
                              public static class CctorPatch
                              {
                                  static void Postfix() { }
                              }

                              [HarmonyPatch(typeof(AdvancedWidget), "", MethodType.Getter, new[] { typeof(int) })]
                              public static class IndexerGetPatch
                              {
                                  static void Postfix(AdvancedWidget __instance, int index, ref int __result) { }
                              }

                              [HarmonyPatch(typeof(AdvancedWidget), "", MethodType.Setter, new[] { typeof(int) })]
                              public static class IndexerSetPatch
                              {
                                  static void Prefix(AdvancedWidget __instance, int index, int value) { }
                              }

                              [HarmonyPatch(typeof(AdvancedWidget), "TryProcess", new[] { typeof(int), typeof(int), typeof(List<string>), typeof(int[]) }, new[] { ArgumentType.Ref, ArgumentType.Out, ArgumentType.Normal, ArgumentType.Normal })]
                              public static class ComplexSigPatch
                              {
                                  static void Postfix(AdvancedWidget __instance, in int input, out int output, List<string> tags, int[] buffer, ref bool __result)
                                  {
                                      output = input;
                                  }
                              }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source, additionalReferences: [extRef]);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }
}