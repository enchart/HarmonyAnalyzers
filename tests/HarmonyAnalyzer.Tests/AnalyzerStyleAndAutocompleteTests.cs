using System.Linq;
using System.Threading.Tasks;
using HarmonyAnalyzer.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Xunit;

namespace HarmonyAnalyzer.Tests;

public class AnalyzerStyleAndAutocompleteTests
{
    [Fact]
    public async Task HARM009_ReportsOnAccessibleMethodAndProperty_SkipsPrivateIndexerAccessorOperator()
    {
        const string source = """
                              using HarmonyLib;

                              public class Target
                              {
                                  public void PublicMethod() { }
                                  private void PrivateMethod() { }
                                  public int PublicProp { get; set; }
                                  private int PrivateProp { get; set; }
                                  public int this[int i] => i;
                                  public static Target operator +(Target a, Target b) => a;
                              }

                              [HarmonyPatch(typeof(Target), "PublicMethod")]
                              public static class PatchPublicMethod { static void Prefix() { } }

                              [HarmonyPatch(typeof(Target), nameof(Target.PublicMethod))]
                              public static class PatchAlreadyNameof { static void Prefix() { } }

                              [HarmonyPatch(typeof(Target), "PrivateMethod")]
                              public static class PatchPrivateMethod { static void Prefix() { } }

                              [HarmonyPatch(typeof(Target), "PublicProp", MethodType.Getter)]
                              public static class PatchPublicProp { static void Postfix() { } }

                              [HarmonyPatch(typeof(Target), "PrivateProp", MethodType.Setter)]
                              public static class PatchPrivateProp { static void Prefix() { } }

                              [HarmonyPatch(typeof(Target), "get_PublicProp")]
                              public static class PatchRawAccessor { static void Postfix() { } }

                              [HarmonyPatch(typeof(Target), "op_Addition")]
                              public static class PatchOperator { static void Prefix() { } }

                              [HarmonyPatch(typeof(Target), "Item", MethodType.Getter, new[] { typeof(int) })]
                              public static class PatchIndexer { static void Postfix() { } }
                              """;

        var diags = await AnalyzerTestHelper.GetAnalyzerDiagnosticsAsync(source);
        var harm009 = diags.Where(d => d.Id == "HARM009").ToArray();
        Assert.Equal(2, harm009.Length);
        Assert.All(harm009, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
    }
}