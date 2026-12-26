# Enchart.Harmony.Analyzers

Roslyn analyzers, code fixes, refactorings, target-name autocomplete, and a static patch registration source generator
for Harmony 2 and HarmonyX. Includes private/internal member resolution in unpublicized external assemblies without
requiring a publicizer.

## Installation

```bash
dotnet add package Enchart.Harmony.Analyzers
```

Or add directly to your `.csproj`:

```xml
<ItemGroup>
  <PackageReference Include="Enchart.Harmony.Analyzers" Version="1.0.0" PrivateAssets="all" />
</ItemGroup>
```

## Diagnostics

| ID        | Severity | Summary                                                                                                   | Code Fix                                                                         |
|-----------|----------|-----------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------|
| `HARM001` | Error    | Target member could not be found on the target type or its base types.                                    | -                                                                                |
| `HARM002` | Error    | Multiple overloads match `[HarmonyPatch]`; specify parameter types to disambiguate.                       | -                                                                                |
| `HARM003` | Error    | Harmony patch method must be declared `static`.                                                           | Make patch method static                                                         |
| `HARM004` | Error    | Invalid `__instance` parameter (used on static target or incompatible type).                              | -                                                                                |
| `HARM005` | Error    | Invalid `__result` parameter (used on `void` target or mismatched type).                                  | -                                                                                |
| `HARM006` | Error    | Invalid patch or hook method return type.                                                                 | -                                                                                |
| `HARM007` | Error    | Invalid injected field or original parameter.                                                             | -                                                                                |
| `HARM008` | Warning  | Class contains Harmony patch methods but lacks `[HarmonyPatch]`, so `PatchAll()` will skip it.            | Add `[HarmonyPatch]` attribute                                                   |
| `HARM009` | Info     | Prefer `nameof(Target.Member)` instead of a string literal for accessible target members.                 | Use `nameof(...)`                                                                |
| `HARM010` | Error    | `MethodType` mismatch (property targets require `Getter`/`Setter`; normal methods must not specify them). | Add `MethodType.Getter` / `MethodType.Setter`, or remove mismatched `MethodType` |
| `HARM011` | Warning  | Duplicate Harmony patch metadata attribute on the same symbol.                                            | -                                                                                |

### Configuring Severities

You can override any diagnostic severity in `.editorconfig`-for example, to disable the `nameof(...)` suggestion or
promote a warning:

```ini
[*.cs]
dotnet_diagnostic.HARM009.severity = none
dotnet_diagnostic.HARM008.severity = error
```

## IDE Features

### Target Name Autocomplete

Completes method and property names inside string literal arguments such as `[HarmonyPatch(typeof(Target), "|")]`,
including private and internal members from unpublicized external assemblies. When `MethodType` is specified, candidates
are filtered accordingly (properties with matching accessors for `Getter`/`Setter`; suppressed for `Constructor`/
`StaticConstructor`). Completion descriptions indicate accessibility, overload count, and required `MethodType` for
properties.

> **JetBrains Rider:** Enable **Settings → Editor → Inspection Settings → Roslyn → Always Prefer Roslyn Completions**
> for string-literal completions to appear.

### Parameter Refactoring

Invoke the quick-action menu (`Alt+Enter` in Rider / `Ctrl+.` in Visual Studio and VS Code) inside a `Prefix`,
`Postfix`, or `Finalizer` parameter list to insert missing injected parameters (`__instance`, `ref __result`, original
target parameters, or `__exception`). When two or more core parameters (`__instance`, `__result`, original parameters)
are missing, a bulk **Add all missing target parameters** action is also offered. Works across JetBrains Rider, Visual
Studio, and VS Code.

### Quick Fixes

- **`HARM003`:** Make patch method `static`.
- **`HARM008`:** Add `[HarmonyPatch]` attribute to the patch class (adds `using HarmonyLib;` if needed).
- **`HARM009`:** Replace string literal target name with `nameof(...)`.
- **`HARM010`:** Add `MethodType.Getter` / `MethodType.Setter` for property targets, or remove `MethodType.Getter` /
  `MethodType.Setter` from normal method targets.

All quick fixes support Fix All across document, project, and solution scopes.

## Source Generator

When a project references `HarmonyLib.Harmony` and contains `[HarmonyPatch]` classes, `PatchAllSourceGenerator` emits
`HarmonyGeneratedPatches.g.cs` with extension methods on `HarmonyLib.Harmony`:

- `PatchAllGenerated(this Harmony harmony)` - applies all discovered `[HarmonyPatch]` classes.
- `PatchAllUncategorizedGenerated(this Harmony harmony)` - emitted when `HarmonyLib.HarmonyPatchCategory` is present;
  applies patch classes without a category.
- `PatchCategoryGenerated(this Harmony harmony, string category)` - emitted when `HarmonyLib.HarmonyPatchCategory` is
  present; applies patch classes matching `category`.

Generation is automatic (no opt-in attribute or MSBuild switch is required). Calling these methods is optional; you can
continue using `harmony.PatchAll()` if preferred.

### `partial` Patch Classes & Fallbacks

- If a patch class (and any enclosing types) is declared `partial` and non-generic, the generator emits direct
  registration code inside that partial declaration so private patch methods can be referenced via `nameof(...)`.
- Otherwise, a private helper method is emitted inside the generated `HarmonyGeneratedPatches` class.
- Classes that use dynamic hooks (`[HarmonyTargetMethod]`, `[HarmonyTargetMethods]`, `[HarmonyPrepare]`,
  `[HarmonyCleanup]`), optional/unknown Harmony attributes, reverse patches, IL manipulators, non-static patch methods,
  unresolved/unbound generic targets, generic target methods, or inaccessible target/parameter types fall back to
  `harmony.CreateClassProcessor(...).Patch()` (or nested `GetNestedType` reflection for inaccessible nested patch
  classes).
- `[HarmonyPriority]`, `[HarmonyBefore]`, and `[HarmonyAfter]` attributes are preserved on emitted `HarmonyMethod`
  instances.
- Empty `[HarmonyPatch]` classes (with no patch methods or dynamic hooks) and generic patch classes are skipped.

### Example

```csharp
using HarmonyLib;

[HarmonyPatch(typeof(Target), nameof(Target.Compute))]
internal static partial class TargetPatches
{
    [HarmonyPrefix]
    private static bool Prefix(int x) => x >= 0;
}

// At startup:
var harmony = new Harmony("com.example.mod");
harmony.PatchAllGenerated();
// Or, when HarmonyPatchCategory is available:
// harmony.PatchCategoryGenerated("Gameplay");
// harmony.PatchAllUncategorizedGenerated();
```

## Requirements & Compatibility

- **Roslyn / SDK:** Roslyn 4.8+ (.NET 8+ SDK)
- **Frameworks:** Harmony 2 and HarmonyX
- **IDEs:** Visual Studio, JetBrains Rider, and VS Code (C# Dev Kit)
