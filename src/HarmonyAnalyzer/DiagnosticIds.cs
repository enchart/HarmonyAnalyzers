namespace HarmonyAnalyzer;

internal static class DiagnosticIds
{
    public const string TargetNotFound = "HARM001";
    public const string AmbiguousTarget = "HARM002";
    public const string PatchMustBeStatic = "HARM003";
    public const string InvalidInstanceParameter = "HARM004";
    public const string InvalidResultParameter = "HARM005";
    public const string InvalidReturnType = "HARM006";
    public const string InvalidInjectedParameter = "HARM007";
    public const string MissingHarmonyPatchAttribute = "HARM008";
    public const string UseNameofInsteadOfString = "HARM009";
    public const string AvailableParameters = "HARM010";
}