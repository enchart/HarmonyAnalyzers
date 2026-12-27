namespace HarmonyAnalyzer.Tests.Helpers;

public static class HarmonyStubs
{
    public const string CoreStubs = """
                                    #nullable enable
                                    using System;
                                    using System.Reflection;

                                    namespace HarmonyLib
                                    {
                                        public enum MethodType
                                        {
                                            Normal = 0,
                                            Getter = 1,
                                            Setter = 2,
                                            Constructor = 3,
                                            StaticConstructor = 4,
                                            Enumerator = 5,
                                            Async = 6
                                        }

                                        public enum ArgumentType
                                        {
                                            Normal = 0,
                                            Ref = 1,
                                            Out = 2,
                                            Pointer = 3
                                        }

                                        public class HarmonyMethod
                                        {
                                            public MethodInfo? method;
                                            public int priority = -1;
                                            public string[]? before;
                                            public string[]? after;

                                            public HarmonyMethod(MethodInfo? method, int priority = -1, string[]? before = null, string[]? after = null, bool? debug = null)
                                            {
                                                this.method = method;
                                                this.priority = priority;
                                                this.before = before;
                                                this.after = after;
                                            }
                                        }

                                        public class PatchProcessor
                                        {
                                            public PatchProcessor(Harmony instance, Type type) { }
                                            public void Patch() { }
                                        }

                                        public class Harmony
                                        {
                                            public Harmony(string id) { }
                                            public MethodInfo? Patch(
                                                MethodBase original,
                                                HarmonyMethod? prefix = null,
                                                HarmonyMethod? postfix = null,
                                                HarmonyMethod? transpiler = null,
                                                HarmonyMethod? finalizer = null) => null;
                                            public PatchProcessor CreateClassProcessor(Type type) => new PatchProcessor(this, type);
                                        }

                                        public static class AccessTools
                                        {
                                            public static MethodInfo? Method(Type type, string name, Type[]? parameters = null, Type[]? generics = null) => null;
                                            public static MethodInfo? PropertyGetter(Type type, string name) => null;
                                            public static MethodInfo? PropertySetter(Type type, string name) => null;
                                            public static ConstructorInfo? Constructor(Type type, Type[]? parameters = null, bool searchForStatic = false) => null;
                                        }

                                        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                                        public class HarmonyPatch : Attribute
                                        {
                                            public Type[]? argumentTypes;
                                            public ArgumentType[]? argumentVariations;

                                            public HarmonyPatch() { }
                                            public HarmonyPatch(Type declaringType) { }
                                            public HarmonyPatch(Type declaringType, Type[] argumentTypes) { }
                                            public HarmonyPatch(Type declaringType, string methodName) { }
                                            public HarmonyPatch(Type declaringType, string methodName, params Type[] argumentTypes) { }
                                            public HarmonyPatch(Type declaringType, string methodName, Type[] argumentTypes, ArgumentType[] argumentVariations) { }
                                            public HarmonyPatch(Type declaringType, MethodType methodType) { }
                                            public HarmonyPatch(Type declaringType, MethodType methodType, params Type[] argumentTypes) { }
                                            public HarmonyPatch(Type declaringType, MethodType methodType, Type[] argumentTypes, ArgumentType[] argumentVariations) { }
                                            public HarmonyPatch(Type declaringType, string methodName, MethodType methodType) { }
                                            public HarmonyPatch(string methodName) { }
                                            public HarmonyPatch(string methodName, params Type[] argumentTypes) { }
                                            public HarmonyPatch(string methodName, Type[] argumentTypes, ArgumentType[] argumentVariations) { }
                                            public HarmonyPatch(string methodName, MethodType methodType) { }
                                            public HarmonyPatch(MethodType methodType) { }
                                            public HarmonyPatch(MethodType methodType, params Type[] argumentTypes) { }
                                            public HarmonyPatch(MethodType methodType, Type[] argumentTypes, ArgumentType[] argumentVariations) { }
                                            public HarmonyPatch(string typeName, string methodName, MethodType methodType = MethodType.Normal) { }
                                            public HarmonyPatch(Type[] argumentTypes) { }
                                            public HarmonyPatch(Type[] argumentTypes, ArgumentType[] argumentVariations) { }
                                        }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyPrefix : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyPostfix : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyTranspiler : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyILManipulator : Attribute { }

                                        public class CodeInstruction { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyFinalizer : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
                                        public class HarmonyReversePatch : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyTargetMethod : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyTargetMethods : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyPrepare : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyCleanup : Attribute { }

                                        [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
                                        public class HarmonyArgument : Attribute
                                        {
                                            public HarmonyArgument(string originalName) { }
                                            public HarmonyArgument(int index) { }
                                            public HarmonyArgument(string originalName, string newName) { }
                                            public HarmonyArgument(int index, string newName) { }
                                        }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyPriority : Attribute
                                        {
                                            public HarmonyPriority(int priority) { }
                                        }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyBefore : Attribute
                                        {
                                            public HarmonyBefore(params string[] before) { }
                                        }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyAfter : Attribute
                                        {
                                            public HarmonyAfter(params string[] after) { }
                                        }

                                        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
                                        public class HarmonyOptional : Attribute { }

                                        [AttributeUsage(AttributeTargets.Class)]
                                        public class HarmonyPatchAll : Attribute { }

                                        [AttributeUsage(AttributeTargets.Method)]
                                        public class HarmonyInfix : Attribute { }
                                    }
                                    """;

    public const string PatchCategoryStub = """
                                            using System;

                                            namespace HarmonyLib
                                            {
                                                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                                                public class HarmonyPatchCategory : Attribute
                                                {
                                                    public HarmonyPatchCategory(string category) { }
                                                }
                                            }
                                            """;
}