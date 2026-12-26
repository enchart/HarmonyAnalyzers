using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.CodeFixes;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class CompletionProviderTests
{
    private const string ExternalWidgetSource = """
                                                using System;

                                                namespace ExternalUI
                                                {
                                                    public class BaseGraphic
                                                    {
                                                        private void BaseSecretMethod() { }
                                                        public virtual void Rebuild() { }
                                                    }

                                                    public class TextMeshProUGUI : BaseGraphic
                                                    {
                                                        private int _fontSize;

                                                        private TextMeshProUGUI() { }

                                                        private void DelayedGraphicRebuild() { }
                                                        private void DelayedGraphicRebuild(bool force) { }
                                                        internal void InternalLayout() { }
                                                        public override void Rebuild() { }

                                                        private int FontSize
                                                        {
                                                            get => _fontSize;
                                                            set => _fontSize = value;
                                                        }

                                                        private string ReadOnlySecret => "secret";

                                                        private int WriteOnlySecret
                                                        {
                                                            set => _fontSize = value;
                                                        }

                                                        public event Action? Changed;
                                                        private void RaiseChanged() => Changed?.Invoke();
                                                    }
                                                }
                                                """;

    [Fact]
    public async Task SourceTargetClass_SuggestsPublicAndPrivateMethods_ExcludesSpecialAndCompilerGenerated()
    {
        const string source = """
                              using System;
                              using HarmonyLib;

                              public class BaseTarget
                              {
                                  public void InheritedPublic() { }
                                  private void InheritedPrivate() { }
                              }

                              public class SourceTarget : BaseTarget
                              {
                                  public SourceTarget() { }
                                  static SourceTarget() { }

                                  public int Value { get; set; }
                                  public event Action? OnChanged;

                                  public void PublicWork()
                                  {
                                      void LocalHelper() { }
                                      LocalHelper();
                                      OnChanged?.Invoke();
                                  }

                                  private void PrivateWork() { }
                                  private void PrivateWork(int x) { }
                                  internal void InternalWork() { }
                              }

                              [HarmonyPatch(typeof(SourceTarget), "$$")]
                              public static class SourcePatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var (items, descriptions) = await GetCompletionsWithDescriptionsAsync(source);
        var names = items.Select(i => i.DisplayText).ToList();

        Assert.Contains("PublicWork", names);
        Assert.Contains("PrivateWork", names);
        Assert.Contains("InternalWork", names);
        Assert.Contains("InheritedPublic", names);
        Assert.Contains("InheritedPrivate", names);
        // Untyped [HarmonyPatch] also includes properties (with Property tag and MethodType hint), sorted after methods.
        Assert.Contains("Value", names);

        // Excludes constructors, property/event accessors, compiler-generated local functions, and System.Object methods.
        Assert.DoesNotContain(".ctor", names);
        Assert.DoesNotContain(".cctor", names);
        Assert.DoesNotContain("get_Value", names);
        Assert.DoesNotContain("set_Value", names);
        Assert.DoesNotContain("add_OnChanged", names);
        Assert.DoesNotContain("remove_OnChanged", names);
        Assert.DoesNotContain("ToString", names);
        Assert.DoesNotContain("GetHashCode", names);
        Assert.DoesNotContain(names, n => n.Contains('<') || n.Contains('>'));

        // Direct members sort ahead of inherited base-class members, and methods sort ahead of properties.
        var directItem = items.Single(i => i.DisplayText == "PublicWork");
        var inheritedItem = items.Single(i => i.DisplayText == "InheritedPublic");
        var propertyItem = items.Single(i => i.DisplayText == "Value");
        Assert.True(string.CompareOrdinal(directItem.SortText, inheritedItem.SortText) < 0);
        Assert.True(string.CompareOrdinal(inheritedItem.SortText, propertyItem.SortText) < 0);
        Assert.Contains(WellKnownTags.Property, propertyItem.Tags);
        Assert.Contains(WellKnownTags.Public, propertyItem.Tags);
        Assert.Contains("requires MethodType.Getter or MethodType.Setter", descriptions["Value"]);

        // Proper tags and descriptions.
        var privateItem = items.Single(i => i.DisplayText == "PrivateWork");
        Assert.Contains(WellKnownTags.Method, privateItem.Tags);
        Assert.Contains(WellKnownTags.Private, privateItem.Tags);
        Assert.Contains("private method on SourceTarget (2 overloads)", descriptions["PrivateWork"]);

        var internalItem = items.Single(i => i.DisplayText == "InternalWork");
        Assert.Contains(WellKnownTags.Method, internalItem.Tags);
        Assert.Contains(WellKnownTags.Internal, internalItem.Tags);
    }

    [Fact]
    public async Task ExternalUnpublicizedPE_SuggestsPrivateMethodsAndPrivateProperties()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(ExternalWidgetSource, "ExternalUI");

        const string methodSource = """
                                    using HarmonyLib;
                                    using ExternalUI;

                                    [HarmonyPatch(typeof(TextMeshProUGUI), "$$")]
                                    public static class ExternalMethodPatch
                                    {
                                        static void Prefix() { }
                                    }
                                    """;

        var (methodItems, methodDescriptions) = await GetCompletionsWithDescriptionsAsync(methodSource, [extRef]);
        var methodNames = methodItems.Select(i => i.DisplayText).ToList();

        Assert.Contains("DelayedGraphicRebuild", methodNames);
        Assert.Contains("InternalLayout", methodNames);
        Assert.Contains("Rebuild", methodNames);
        Assert.Contains("BaseSecretMethod", methodNames);
        // Untyped [HarmonyPatch] also includes private properties from external unpublicized PE assemblies.
        Assert.Contains("FontSize", methodNames);
        Assert.Contains("ReadOnlySecret", methodNames);
        Assert.Contains("WriteOnlySecret", methodNames);
        Assert.DoesNotContain(".ctor", methodNames);
        Assert.DoesNotContain("get_FontSize", methodNames);
        Assert.DoesNotContain("set_FontSize", methodNames);
        Assert.DoesNotContain("add_Changed", methodNames);
        Assert.DoesNotContain("ToString", methodNames);

        var delayed = methodItems.Single(i => i.DisplayText == "DelayedGraphicRebuild");
        Assert.Contains(WellKnownTags.Method, delayed.Tags);
        Assert.Contains(WellKnownTags.Private, delayed.Tags);
        Assert.Contains("private method on TextMeshProUGUI (2 overloads)", methodDescriptions["DelayedGraphicRebuild"]);

        // Direct member sorts ahead of inherited base member, and methods sort ahead of properties.
        var baseMethod = methodItems.Single(i => i.DisplayText == "BaseSecretMethod");
        var untypedFontSize = methodItems.Single(i => i.DisplayText == "FontSize");
        Assert.True(string.CompareOrdinal(delayed.SortText, baseMethod.SortText) < 0);
        Assert.True(string.CompareOrdinal(baseMethod.SortText, untypedFontSize.SortText) < 0);
        Assert.Contains(WellKnownTags.Property, untypedFontSize.Tags);
        Assert.Contains(WellKnownTags.Private, untypedFontSize.Tags);
        Assert.Contains("requires MethodType.Getter or MethodType.Setter", methodDescriptions["FontSize"]);
        Assert.Contains("requires MethodType.Getter", methodDescriptions["ReadOnlySecret"]);
        Assert.Contains("requires MethodType.Setter", methodDescriptions["WriteOnlySecret"]);

        // Overridden method Rebuild should not be double-counted across TextMeshProUGUI and BaseGraphic.
        Assert.DoesNotContain("overloads", methodDescriptions["Rebuild"]);

        const string propSource = """
                                  using HarmonyLib;
                                  using ExternalUI;

                                  [HarmonyPatch(typeof(TextMeshProUGUI), "$$", MethodType.Getter)]
                                  public static class ExternalPropPatch
                                  {
                                      static void Prefix() { }
                                  }
                                  """;

        var (propItems, propDescriptions) = await GetCompletionsWithDescriptionsAsync(propSource, [extRef]);
        var propNames = propItems.Select(i => i.DisplayText).ToList();

        Assert.Contains("FontSize", propNames);
        Assert.Contains("ReadOnlySecret", propNames);
        Assert.DoesNotContain("WriteOnlySecret", propNames);
        Assert.DoesNotContain("DelayedGraphicRebuild", propNames);

        var fontSize = propItems.Single(i => i.DisplayText == "FontSize");
        Assert.Contains(WellKnownTags.Property, fontSize.Tags);
        Assert.Contains(WellKnownTags.Private, fontSize.Tags);
        Assert.Contains("private property { get; set; } on TextMeshProUGUI", propDescriptions["FontSize"]);
    }

    [Fact]
    public async Task MethodTypeGetterAndSetter_SuggestsOnlyMatchingProperties()
    {
        const string getterSource = """
                                    using HarmonyLib;

                                    public class PropTarget
                                    {
                                        public int ReadWrite { get; set; }
                                        private string ReadOnly => "x";
                                        private int WriteOnly { set { } }
                                        public void NormalMethod() { }
                                    }

                                    [HarmonyPatch(typeof(PropTarget), "$$", MethodType.Getter)]
                                    public static class GetterPatch
                                    {
                                        static void Postfix() { }
                                    }
                                    """;

        var (getterItems, _) = await GetCompletionsWithDescriptionsAsync(getterSource);
        var getterNames = getterItems.Select(i => i.DisplayText).ToList();

        Assert.Contains("ReadWrite", getterNames);
        Assert.Contains("ReadOnly", getterNames);
        Assert.DoesNotContain("WriteOnly", getterNames);
        Assert.DoesNotContain("NormalMethod", getterNames);

        const string setterSource = """
                                    using HarmonyLib;

                                    public class PropTarget
                                    {
                                        public int ReadWrite { get; set; }
                                        private string ReadOnly => "x";
                                        private int WriteOnly { set { } }
                                        public void NormalMethod() { }
                                    }

                                    [HarmonyPatch(typeof(PropTarget), "$$", MethodType.Setter)]
                                    public static class SetterPatch
                                    {
                                        static void Prefix() { }
                                    }
                                    """;

        var (setterItems, _) = await GetCompletionsWithDescriptionsAsync(setterSource);
        var setterNames = setterItems.Select(i => i.DisplayText).ToList();

        Assert.Contains("ReadWrite", setterNames);
        Assert.Contains("WriteOnly", setterNames);
        Assert.DoesNotContain("ReadOnly", setterNames);
        Assert.DoesNotContain("NormalMethod", setterNames);
    }

    [Fact]
    public async Task ClassLevelTypeAndMethodLevelHarmonyPatch_ResolvesTargetAndSuggestsMembers()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Execute() { }
                                  private void SecretStep() { }
                              }

                              [HarmonyPatch(typeof(Target))]
                              public static class TargetPatches
                              {
                                  [HarmonyPatch("$$")]
                                  static void Prefix() { }
                              }
                              """;

        var (items, _) = await GetCompletionsWithDescriptionsAsync(source);
        var names = items.Select(i => i.DisplayText).ToList();

        Assert.Contains("Execute", names);
        Assert.Contains("SecretStep", names);
    }

    [Fact]
    public async Task NamedMethodNameArgument_SuggestsTargetMembers()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void Execute() { }
                                  private void SecretStep() { }
                              }

                              [HarmonyPatch(typeof(Target), methodName: "$$")]
                              public static class NamedArgPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var (items, _) = await GetCompletionsWithDescriptionsAsync(source);
        var names = items.Select(i => i.DisplayText).ToList();

        Assert.Contains("Execute", names);
        Assert.Contains("SecretStep", names);
    }

    [Fact]
    public async Task MethodTypeConstructorAndNonHarmonyPatchStrings_OfferNoCompletions()
    {
        const string ctorSource = """
                                  using HarmonyLib;

                                  public class Target
                                  {
                                      public Target() { }
                                      public void Execute() { }
                                  }

                                  [HarmonyPatch(typeof(Target), "$$", MethodType.Constructor)]
                                  public static class CtorPatch
                                  {
                                      static void Prefix() { }
                                  }
                                  """;

        var (ctorItems, _) = await GetCompletionsWithDescriptionsAsync(ctorSource);
        Assert.Empty(ctorItems);

        const string nonPatchSource = """
                                      using System;
                                      using HarmonyLib;

                                      public class OtherAttrAttribute : Attribute
                                      {
                                          public OtherAttrAttribute(Type t, string s) { }
                                      }

                                      public class Target
                                      {
                                          public void Execute() { }
                                      }

                                      [OtherAttr(typeof(Target), "$$")]
                                      public static class NotAPatch
                                      {
                                          static void Foo()
                                          {
                                              var s = "hello";
                                          }
                                      }
                                      """;

        var (otherAttrItems, _) = await GetCompletionsWithDescriptionsAsync(nonPatchSource);
        Assert.Empty(otherAttrItems);

        const string plainStringSource = """
                                         public class Plain
                                         {
                                             void Test()
                                             {
                                                 var s = "$$";
                                             }
                                         }
                                         """;

        var (plainItems, _) = await GetCompletionsWithDescriptionsAsync(plainStringSource);
        Assert.Empty(plainItems);
    }

    [Theory]
    [InlineData("\"$$\"", "")]
    [InlineData("\"Ca$$\"", "Ca")]
    [InlineData("\"$$Ca\"", "Ca")]
    [InlineData("\"C$$a\"", "Ca")]
    public async Task CompletionListSpan_ExcludesQuotes_AtAllPositionsInsideLiteral(string literalWithCaret,
        string expectedInnerText)
    {
        var sourceWithCaret = $$"""
                                using HarmonyLib;

                                public class Target
                                {
                                    public void Calculate() { }
                                    private void CacheResult() { }
                                }

                                [HarmonyPatch(typeof(Target), {{literalWithCaret}})]
                                public static class SpanPatch
                                {
                                    static void Prefix() { }
                                }
                                """;

        var markerIndex = sourceWithCaret.IndexOf("$$", StringComparison.Ordinal);
        var source = sourceWithCaret.Remove(markerIndex, 2);
        var (workspace, document) = AnalyzerTestHelper.CreateWorkspaceDocument(source);
        using (workspace)
        {
            var provider = new HarmonyTargetCompletionProvider();
            var context = CreateCompletionContext(provider, document, markerIndex, workspace);
            await provider.ProvideCompletionsAsync(context);

            var items = GetItemsFromContext(context);
            Assert.Contains(items, i => i.DisplayText == "Calculate");
            Assert.Contains(items, i => i.DisplayText == "CacheResult");

            var actualInnerText = source.Substring(context.CompletionListSpan.Start, context.CompletionListSpan.Length);
            Assert.Equal(expectedInnerText, actualInnerText);
        }
    }

    [Fact]
    public async Task RepeatedCompletionCalls_ReturnConsistentCachedResults()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(ExternalWidgetSource, "ExternalUI");

        const string sourceWithCaret = """
                                       using HarmonyLib;
                                       using ExternalUI;

                                       [HarmonyPatch(typeof(TextMeshProUGUI), "$$")]
                                       public static class CachedPatch
                                       {
                                           static void Prefix() { }
                                       }
                                       """;

        var markerIndex = sourceWithCaret.IndexOf("$$", StringComparison.Ordinal);
        var source = sourceWithCaret.Remove(markerIndex, 2);
        var (workspace, document) = AnalyzerTestHelper.CreateWorkspaceDocument(source, additionalReferences: [extRef]);
        using (workspace)
        {
            var provider = new HarmonyTargetCompletionProvider();

            var ctx1 = CreateCompletionContext(provider, document, markerIndex, workspace);
            await provider.ProvideCompletionsAsync(ctx1);
            var items1 = GetItemsFromContext(ctx1);

            var ctx2 = CreateCompletionContext(provider, document, markerIndex, workspace);
            await provider.ProvideCompletionsAsync(ctx2);
            var items2 = GetItemsFromContext(ctx2);

            Assert.NotEmpty(items1);
            Assert.Equal(
                items1.Select(i => (i.DisplayText, i.SortText, i.Properties["Kind"], i.Properties["DeclaringType"],
                    i.Properties.GetValueOrDefault("OverloadCount"), i.Properties.GetValueOrDefault("Accessors"))),
                items2.Select(i => (i.DisplayText, i.SortText, i.Properties["Kind"], i.Properties["DeclaringType"],
                    i.Properties.GetValueOrDefault("OverloadCount"), i.Properties.GetValueOrDefault("Accessors"))));
            Assert.Equal(ctx1.CompletionListSpan, ctx2.CompletionListSpan);
        }
    }

    [Fact]
    public void ShouldTriggerCompletion_MatchesExpectedTriggers()
    {
        var provider = new HarmonyTargetCompletionProvider();
        var text = SourceText.From("");

        Assert.True(provider.ShouldTriggerCompletion(text, 0, CompletionTrigger.Invoke, null!));
        Assert.True(provider.ShouldTriggerCompletion(text, 0, CompletionTrigger.CreateInsertionTrigger('"'), null!));
        Assert.True(provider.ShouldTriggerCompletion(text, 0, CompletionTrigger.CreateInsertionTrigger('A'), null!));
        Assert.True(provider.ShouldTriggerCompletion(text, 0, CompletionTrigger.CreateInsertionTrigger('_'), null!));
        Assert.False(provider.ShouldTriggerCompletion(text, 0, CompletionTrigger.CreateInsertionTrigger(' '), null!));
        Assert.False(provider.ShouldTriggerCompletion(text, 0, CompletionTrigger.CreateDeletionTrigger('A'), null!));
    }

    [Fact]
    public async Task ExplicitMethodTypeNormal_ExcludesProperties()
    {
        var extRef = AnalyzerTestHelper.CompileExternalAssembly(ExternalWidgetSource, "ExternalUINormal");

        const string source = """
                              using HarmonyLib;
                              using ExternalUI;

                              [HarmonyPatch(typeof(TextMeshProUGUI), "$$", MethodType.Normal)]
                              public static class ExplicitNormalPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var (items, _) = await GetCompletionsWithDescriptionsAsync(source, [extRef]);
        var names = items.Select(i => i.DisplayText).ToList();

        Assert.Contains("DelayedGraphicRebuild", names);
        Assert.Contains("BaseSecretMethod", names);
        Assert.DoesNotContain("FontSize", names);
        Assert.DoesNotContain("ReadOnlySecret", names);
        Assert.DoesNotContain("WriteOnlySecret", names);
    }

    [Fact]
    public async Task UntypedCompletion_SortsDirectBeforeInherited_WithinBothMethodsAndProperties()
    {
        const string source = """
                              using HarmonyLib;

                              public class BaseTarget
                              {
                                  public void ABaseMethod() { }
                                  public int ABaseProp { get; set; }
                              }

                              public class DerivedTarget : BaseTarget
                              {
                                  public void ZDerivedMethod() { }
                                  public int ZDerivedProp { get; set; }
                              }

                              [HarmonyPatch(typeof(DerivedTarget), "$$")]
                              public static class HierarchyPatch
                              {
                                  static void Prefix() { }
                              }
                              """;

        var (items, _) = await GetCompletionsWithDescriptionsAsync(source);
        var sorted = items.OrderBy(i => i.SortText, StringComparer.Ordinal).Select(i => i.DisplayText).ToList();

        var idxDerivedMethod = sorted.IndexOf("ZDerivedMethod");
        var idxBaseMethod = sorted.IndexOf("ABaseMethod");
        var idxDerivedProp = sorted.IndexOf("ZDerivedProp");
        var idxBaseProp = sorted.IndexOf("ABaseProp");

        Assert.True(idxDerivedMethod >= 0 && idxBaseMethod > idxDerivedMethod);
        Assert.True(idxDerivedProp > idxBaseMethod);
        Assert.True(idxBaseProp > idxDerivedProp);
    }

    [Fact]
    public async Task StaticConstructor_TypeNameArg_VerbatimString_AndInheritedClassMethodType()
    {
        const string cctorSource = """
                                   using HarmonyLib;

                                   public class Target
                                   {
                                       static Target() { }
                                       public void Run() { }
                                   }

                                   [HarmonyPatch(typeof(Target), "$$", MethodType.StaticConstructor)]
                                   public static class CctorPatch
                                   {
                                       static void Prefix() { }
                                   }
                                   """;

        var (cctorItems, _) = await GetCompletionsWithDescriptionsAsync(cctorSource);
        Assert.Empty(cctorItems);

        const string typeNameArgSource = """
                                         using HarmonyLib;

                                         [HarmonyPatch("$$", "Run")]
                                         public static class TypeNameArgPatch
                                         {
                                             static void Prefix() { }
                                         }
                                         """;

        var (typeNameItems, _) = await GetCompletionsWithDescriptionsAsync(typeNameArgSource);
        Assert.Empty(typeNameItems);

        const string verbatimAndInheritedMethodTypeSource = """
                                                            using HarmonyLib;

                                                            public class Target
                                                            {
                                                                public void Run() { }
                                                                public int Score { get; set; }
                                                            }

                                                            [HarmonyPatch(typeof(Target), MethodType.Getter)]
                                                            public static class InheritedGetterPatch
                                                            {
                                                                [HarmonyPatch(@"$$")]
                                                                static void Postfix() { }
                                                            }
                                                            """;

        var (inheritedItems, _) = await GetCompletionsWithDescriptionsAsync(verbatimAndInheritedMethodTypeSource);
        var inheritedNames = inheritedItems.Select(i => i.DisplayText).ToList();
        Assert.Contains("Score", inheritedNames);
        Assert.DoesNotContain("Run", inheritedNames);
    }

    private static async Task<(ImmutableArray<CompletionItem> Items, Dictionary<string, string> Descriptions)>
        GetCompletionsWithDescriptionsAsync(
            string sourceWithCaret,
            IEnumerable<MetadataReference>? additionalReferences = null)
    {
        var markerIndex = sourceWithCaret.IndexOf("$$", StringComparison.Ordinal);
        if (markerIndex < 0)
            throw new ArgumentException("Source must contain '$$' caret marker.", nameof(sourceWithCaret));

        var source = sourceWithCaret.Remove(markerIndex, 2);
        var (workspace, document) =
            AnalyzerTestHelper.CreateWorkspaceDocument(source, additionalReferences: additionalReferences);
        using (workspace)
        {
            var provider = new HarmonyTargetCompletionProvider();
            var context = CreateCompletionContext(provider, document, markerIndex, workspace);
            await provider.ProvideCompletionsAsync(context);

            var items = GetItemsFromContext(context);
            var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                var desc = await provider.GetDescriptionAsync(document, item, CancellationToken.None);
                descriptions[item.DisplayText] = desc?.Text ?? string.Empty;
            }

            return (items, descriptions);
        }
    }

    private static CompletionContext CreateCompletionContext(
        CompletionProvider provider,
        Document document,
        int position,
        Workspace workspace)
    {
        var ctors = typeof(CompletionContext).GetConstructors(BindingFlags.Instance | BindingFlags.Public |
                                                              BindingFlags.NonPublic);
        foreach (var ctor in ctors)
        {
            var parameters = ctor.GetParameters();
            var args = new object?[parameters.Length];
            var matched = true;

            for (var i = 0; i < parameters.Length; i++)
            {
                var pType = parameters[i].ParameterType;
                if (pType == typeof(CompletionProvider))
                    args[i] = provider;
                else if (pType == typeof(Document))
                    args[i] = document;
                else if (pType == typeof(int))
                    args[i] = position;
                else if (pType == typeof(TextSpan))
                    args[i] = new TextSpan(position, 0);
                else if (pType == typeof(CompletionTrigger))
                    args[i] = CompletionTrigger.Invoke;
                else if (pType == typeof(CancellationToken))
                    args[i] = CancellationToken.None;
                else if (pType.Name == "OptionSet")
                    args[i] = workspace.Options;
                else if (pType.IsValueType)
                    args[i] = Activator.CreateInstance(pType);
                else
                    args[i] = null;
            }

            if (matched)
                return (CompletionContext)ctor.Invoke(args);
        }

        throw new InvalidOperationException("Unable to construct Roslyn CompletionContext.");
    }

    private static ImmutableArray<CompletionItem> GetItemsFromContext(CompletionContext context)
    {
        var prop = typeof(CompletionContext).GetProperty("Items",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.GetValue(context) is IEnumerable<CompletionItem> items)
            return [.. items];

        var field = typeof(CompletionContext).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(context) is IEnumerable<CompletionItem> fieldItems)
            return [.. fieldItems];

        return ImmutableArray<CompletionItem>.Empty;
    }
}