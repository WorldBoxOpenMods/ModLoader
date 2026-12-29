using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using HarmonyLib.Tools;
using Mono.Cecil;
using Mono.Cecil.Pdb;
using MonoMod.RuntimeDetour;
using NeoModLoader.api;
using NeoModLoader.api.attributes;
using NeoModLoader.constants;
using NeoModLoader.services;
using Instruction = Mono.Cecil.Cil.Instruction;
using MemoryStream = System.IO.MemoryStream;
using OpCode = Mono.Cecil.Cil.OpCode;
using OpCodes = System.Reflection.Emit.OpCodes;
using VariableReference = Mono.Cecil.Cil.VariableReference;

namespace NeoModLoader.utils;

internal static class ModReloadUtils
{
    private static IReloadable _mod;
    private static ModDeclare _mod_declare;
    private static string _new_compiled_dll_path;
    private static string _new_compiled_pdb_path;
    private static AssemblyDefinition _old_assembly_definition;
    private static ModuleDefinition _new_module;
    private static Lazy<Assembly> _new_runtime_assembly;
    private static Dictionary<string, MethodDefinition> _old_method_definitions_by_identity = new();
    private static Dictionary<string, FieldDefinition> _old_field_definitions_by_identity = new();
    private static Dictionary<OpCode, System.Reflection.Emit.OpCode> _op_code_map = new();

    private static Dictionary<MethodDefinition, MethodInfo> _generated_methods_by_definition = new();

    private static Dictionary<Type, MethodInfo> _emit_method_cache = new();
    private static readonly Dictionary<Assembly, byte[]> _original_assemblies = new();
    private static readonly Dictionary<Assembly, List<Detour>> _active_patches = new();

    internal static bool Prepare(IReloadable pMod, ModDeclare pModDeclare)
    {
        _mod = pMod;
        _mod_declare = pModDeclare;
        _new_compiled_dll_path = Path.Combine(Paths.CompiledModsPath, $"{pModDeclare.UID}.dll");
        _new_compiled_pdb_path = Path.Combine(Paths.CompiledModsPath, $"{pModDeclare.UID}.pdb");

        var loaded = pMod.GetType().Assembly;
        if (!_original_assemblies.TryGetValue(loaded, out var original))
        {
            if (!File.Exists(_new_compiled_dll_path))
            {
                LogService.LogError($"No compiled DLL found for mod {pModDeclare.UID}.");
                return false;
            }
            original = File.ReadAllBytes(_new_compiled_dll_path);
        }

        _old_assembly_definition = AssemblyDefinition.ReadAssembly(new MemoryStream(original, false));
        if (_old_assembly_definition.MainModule.Mvid != loaded.ManifestModule.ModuleVersionId)
        {
            LogService.LogError($"The cached DLL for {pModDeclare.UID} does not match the loaded mod. Restart required.");
            return false;
        }

        _original_assemblies[loaded] = original;
        return true;
    }

    internal static void Finish()
    {
        _old_assembly_definition?.Dispose();
        _old_assembly_definition = null;
        _old_method_definitions_by_identity.Clear();
        _old_field_definitions_by_identity.Clear();
        _generated_methods_by_definition.Clear();
        _new_module = null;
        _new_runtime_assembly = null;
        _mod = null;
        _mod_declare = null;
    }

    internal static bool CompileNew()
    {
        if (!ModCompileLoadService.TryCompileModAtRuntime(_mod_declare, true)) return false;
        foreach (var type in EnumerateTypesRecursive(_old_assembly_definition.MainModule.Types))
        {
            foreach (var method in type.Methods)
            {
                _old_method_definitions_by_identity[GetMethodIdentity(method)] = method;
            }
            foreach (var field in type.Fields)
            {
                _old_field_definitions_by_identity[GetFieldIdentity(field)] = field;
            }
        }

        return true;
    }

    private static List<TypeDefinition> EnumerateTypesRecursive(IEnumerable<TypeDefinition> types)
    {
        var result = new List<TypeDefinition>();
        CollectTypesRecursive(types, result);
        return result;
    }

    private static void CollectTypesRecursive(IEnumerable<TypeDefinition> types, List<TypeDefinition> result)
    {
        foreach (var type in types)
        {
            result.Add(type);
            CollectTypesRecursive(type.NestedTypes, result);
        }
    }

    private static bool IsHotfixable(MethodDefinition methodDefinition)
    {
        return methodDefinition.CustomAttributes.Any(attribute =>
                   attribute.AttributeType.FullName == typeof(HotfixableAttribute).FullName)
               || methodDefinition.DeclaringType.CustomAttributes.Any(attribute =>
                   attribute.AttributeType.FullName == typeof(HotfixableAttribute).FullName);
    }

    private static bool IsCompilerGenerated(Mono.Cecil.ICustomAttributeProvider provider)
    {
        return provider.CustomAttributes.Any(
            attribute => attribute.AttributeType.FullName == typeof(CompilerGeneratedAttribute).FullName
        );
    }

    private static bool IsCompilerGenerated(MethodDefinition methodDefinition)
    {
        return IsCompilerGenerated((Mono.Cecil.ICustomAttributeProvider)methodDefinition)
               || IsCompilerGenerated((Mono.Cecil.ICustomAttributeProvider)methodDefinition.DeclaringType)
               || methodDefinition.Name.Contains("<");
    }

    private static bool IsGenericHotfixUnsupported(MethodDefinition methodDefinition)
    {
        return methodDefinition.HasGenericParameters || methodDefinition.DeclaringType.HasGenericParameters;
    }

    private static string GetMethodIdentity(MethodReference methodReference)
    {
        var builder = new StringBuilder();
        builder.Append(GetTypeIdentity(methodReference.DeclaringType));
        builder.Append("::");
        builder.Append(methodReference.Name);
        builder.Append("|g=");
        builder.Append(GetMethodGenericArity(methodReference));
        builder.Append("|margs=");
        foreach (var generic_argument in GetMethodGenericArguments(methodReference))
        {
            builder.Append('[');
            builder.Append(GetTypeIdentity(generic_argument));
            builder.Append(']');
        }
        builder.Append("|ret=");
        builder.Append(GetTypeIdentity(methodReference.ReturnType));
        builder.Append("|params=");

        foreach (var parameter in methodReference.Parameters)
        {
            builder.Append('[');
            builder.Append(GetTypeIdentity(parameter.ParameterType));
            builder.Append("|in=");
            builder.Append(parameter.IsIn ? '1' : '0');
            builder.Append("|out=");
            builder.Append(parameter.IsOut ? '1' : '0');
            builder.Append(']');
        }

        return builder.ToString();
    }

    private static string GetMethodIdentity(MethodBase methodBase)
    {
        var builder = new StringBuilder();
        builder.Append(GetTypeIdentity(methodBase.DeclaringType));
        builder.Append("::");
        builder.Append(methodBase.Name);
        builder.Append("|g=");
        builder.Append(GetMethodGenericArity(methodBase));
        builder.Append("|margs=");
        foreach (var generic_argument in GetMethodGenericArguments(methodBase))
        {
            builder.Append('[');
            builder.Append(GetTypeIdentity(generic_argument));
            builder.Append(']');
        }
        builder.Append("|ret=");
        builder.Append(methodBase is MethodInfo methodInfo
            ? GetTypeIdentity(methodInfo.ReturnType)
            : typeof(void).FullName);
        builder.Append("|params=");

        foreach (var parameter in methodBase.GetParameters())
        {
            builder.Append('[');
            builder.Append(GetTypeIdentity(parameter.ParameterType));
            builder.Append("|in=");
            builder.Append(parameter.IsIn ? '1' : '0');
            builder.Append("|out=");
            builder.Append(parameter.IsOut ? '1' : '0');
            builder.Append(']');
        }

        return builder.ToString();
    }

    private static int GetMethodGenericArity(MethodReference methodReference)
    {
        return methodReference switch
        {
            GenericInstanceMethod genericInstanceMethod => genericInstanceMethod.ElementMethod.GenericParameters.Count,
            _ => methodReference.GenericParameters.Count
        };
    }

    private static int GetMethodGenericArity(MethodBase methodBase)
    {
        return methodBase is not MethodInfo methodInfo
            ? 0
            : methodInfo.IsGenericMethodDefinition
                ? methodInfo.GetGenericArguments().Length
                : methodInfo.IsGenericMethod
                    ? methodInfo.GetGenericMethodDefinition().GetGenericArguments().Length
                    : 0;
    }

    private static IEnumerable<TypeReference> GetMethodGenericArguments(MethodReference methodReference)
    {
        return methodReference is GenericInstanceMethod genericInstanceMethod
            ? genericInstanceMethod.GenericArguments
            : Enumerable.Empty<TypeReference>();
    }

    private static IEnumerable<Type> GetMethodGenericArguments(MethodBase methodBase)
    {
        return methodBase is MethodInfo methodInfo && methodInfo.IsGenericMethod && !methodInfo.IsGenericMethodDefinition
            ? methodInfo.GetGenericArguments()
            : Enumerable.Empty<Type>();
    }

    private static string GetFieldIdentity(FieldReference fieldReference)
    {
        return $"{GetTypeIdentity(fieldReference.DeclaringType)}::{fieldReference.Name}|{GetTypeIdentity(fieldReference.FieldType)}";
    }

    private static string GetTypeIdentity(TypeReference typeReference)
    {
        return typeReference switch
        {
            null => string.Empty,
            ByReferenceType byReferenceType => $"{GetTypeIdentity(byReferenceType.ElementType)}&",
            PointerType pointerType => $"{GetTypeIdentity(pointerType.ElementType)}*",
            ArrayType arrayType => arrayType.Rank == 1
                ? $"{GetTypeIdentity(arrayType.ElementType)}[]"
                : $"{GetTypeIdentity(arrayType.ElementType)}[{new string(',', arrayType.Rank - 1)}]",
            RequiredModifierType requiredModifierType =>
                $"{GetTypeIdentity(requiredModifierType.ElementType)} modreq({GetTypeIdentity(requiredModifierType.ModifierType)})",
            OptionalModifierType optionalModifierType =>
                $"{GetTypeIdentity(optionalModifierType.ElementType)} modopt({GetTypeIdentity(optionalModifierType.ModifierType)})",
            GenericParameter genericParameter => $"!{genericParameter.Position}:{genericParameter.Name}",
            GenericInstanceType genericInstanceType => $"{GetTypeIdentity(genericInstanceType.ElementType)}<{string.Join(",", genericInstanceType.GenericArguments.Select(GetTypeIdentity))}>",
            SentinelType sentinelType => $"{GetTypeIdentity(sentinelType.ElementType)} sentinel",
            PinnedType pinnedType => $"{GetTypeIdentity(pinnedType.ElementType)} pinned",
            _ => typeReference.FullName
        };
    }

    private static string GetTypeIdentity(Type type)
    {
        if (type == null) return string.Empty;
        if (type.IsByRef) return $"{GetTypeIdentity(type.GetElementType())}&";
        if (type.IsPointer) return $"{GetTypeIdentity(type.GetElementType())}*";
        if (type.IsArray)
        {
            return type.GetArrayRank() == 1
                ? $"{GetTypeIdentity(type.GetElementType())}[]"
                : $"{GetTypeIdentity(type.GetElementType())}[{new string(',', type.GetArrayRank() - 1)}]";
        }

        if (type.IsGenericParameter)
        {
            return $"!{type.GenericParameterPosition}:{type.Name}";
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var generic_definition = type.GetGenericTypeDefinition();
            return $"{generic_definition.FullName}<{string.Join(",", type.GetGenericArguments().Select(GetTypeIdentity))}>";
        }

        return type.FullName ?? type.Name;
    }

    private static string ToReflectionTypeName(string fullName)
    {
        return fullName.Replace('/', '+');
    }

    private static Assembly FindLoadedAssembly(string assemblyName)
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name == assemblyName);
    }

    private static Type FindLoadedType(string fullName)
    {
        var reflection_name = ToReflectionTypeName(fullName);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var runtime_type = assembly.GetType(reflection_name, false);
            if (runtime_type != null)
            {
                return runtime_type;
            }
        }

        return null;
    }

    private sealed class RuntimeGenericContext
    {
        public RuntimeGenericContext(Type[] typeArguments, Type[] methodArguments)
        {
            TypeArguments = typeArguments ?? Array.Empty<Type>();
            MethodArguments = methodArguments ?? Array.Empty<Type>();
        }

        public Type[] TypeArguments { get; }
        public Type[] MethodArguments { get; }
    }

    private static RuntimeGenericContext CreateRuntimeGenericContext(TypeReference declaringTypeReference,
        MethodReference methodReference = null)
    {
        Type[] type_arguments = Array.Empty<Type>();
        if (declaringTypeReference is GenericInstanceType generic_instance_type)
        {
            type_arguments = generic_instance_type.GenericArguments
                .Select(argument => ResolveRuntimeType(argument))
                .ToArray();
        }

        Type[] method_arguments = Array.Empty<Type>();
        if (methodReference is GenericInstanceMethod generic_instance_method)
        {
            method_arguments = generic_instance_method.GenericArguments
                .Select(argument => ResolveRuntimeType(argument))
                .ToArray();
        }

        return type_arguments.Length == 0 && method_arguments.Length == 0
            ? null
            : new RuntimeGenericContext(type_arguments, method_arguments);
    }

    private static Type ResolveRuntimeType(TypeReference typeReference)
    {
        return ResolveRuntimeType(typeReference, null);
    }

    private static Type ResolveRuntimeType(TypeReference typeReference, RuntimeGenericContext genericContext)
    {
        if (typeReference == null) return null;

        switch (typeReference)
        {
            case ByReferenceType byReferenceType:
            {
                var elementType = ResolveRuntimeType(byReferenceType.ElementType, genericContext);
                return elementType?.MakeByRefType();
            }
            case PointerType pointerType:
            {
                var elementType = ResolveRuntimeType(pointerType.ElementType, genericContext);
                return elementType?.MakePointerType();
            }
            case ArrayType arrayType:
            {
                var elementType = ResolveRuntimeType(arrayType.ElementType, genericContext);
                if (elementType == null) return null;
                return arrayType.Rank == 1 ? elementType.MakeArrayType() : elementType.MakeArrayType(arrayType.Rank);
            }
            case RequiredModifierType requiredModifierType:
                return ResolveRuntimeType(requiredModifierType.ElementType, genericContext);
            case OptionalModifierType optionalModifierType:
                return ResolveRuntimeType(optionalModifierType.ElementType, genericContext);
            case PinnedType pinnedType:
                return ResolveRuntimeType(pinnedType.ElementType, genericContext);
            case SentinelType sentinelType:
                return ResolveRuntimeType(sentinelType.ElementType, genericContext);
            case GenericInstanceType genericInstanceType:
            {
                var genericType = ResolveRuntimeType(genericInstanceType.ElementType, genericContext);
                if (genericType == null) return null;
                var genericArguments = genericInstanceType.GenericArguments
                    .Select(argument => ResolveRuntimeType(argument, genericContext))
                    .ToArray();
                return genericArguments.Any(argument => argument == null)
                    ? null
                    : genericType.MakeGenericType(genericArguments);
            }
            case GenericParameter genericParameter:
            {
                if (genericParameter.Type == GenericParameterType.Type
                    && genericParameter.Position < genericContext?.TypeArguments.Length)
                {
                    return genericContext.TypeArguments[genericParameter.Position];
                }

                if (genericParameter.Type == GenericParameterType.Method
                    && genericParameter.Position < genericContext?.MethodArguments.Length)
                {
                    return genericContext.MethodArguments[genericParameter.Position];
                }

                return null;
            }
        }

        var runtimeAssembly = _mod?.GetType().Assembly;
        var runtimeType = runtimeAssembly?.GetType(ToReflectionTypeName(typeReference.FullName));
        if (runtimeType != null) return runtimeType;

        if (_new_module?.GetType(typeReference.FullName) != null)
            return _new_runtime_assembly.Value.GetType(ToReflectionTypeName(typeReference.FullName));

        runtimeType = AccessTools.TypeByName(ToReflectionTypeName(typeReference.FullName)) ?? FindLoadedType(typeReference.FullName);
        if (runtimeType != null) return runtimeType;

        try
        {
            var resolved_type = typeReference.Resolve();
            if (resolved_type == null) return null;
            var loaded_assembly = FindLoadedAssembly(resolved_type.Module.Assembly.Name.Name);
            return loaded_assembly?.GetType(ToReflectionTypeName(resolved_type.FullName), false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool RuntimeTypeMatches(TypeReference typeReference, Type runtimeType, RuntimeGenericContext genericContext)
    {
        if (runtimeType == null) return false;

        var resolved_runtime_type = ResolveRuntimeType(typeReference, genericContext);
        if (resolved_runtime_type != null)
        {
            return GetTypeIdentity(resolved_runtime_type) == GetTypeIdentity(runtimeType);
        }

        return GetTypeIdentity(typeReference) == GetTypeIdentity(runtimeType);
    }

    private static bool RuntimeParameterMatches(ParameterDefinition parameterDefinition, ParameterInfo parameterInfo,
        RuntimeGenericContext genericContext, bool requireParameterDirection)
    {
        if (!RuntimeTypeMatches(parameterDefinition.ParameterType, parameterInfo.ParameterType, genericContext))
        {
            return false;
        }

        if (!requireParameterDirection)
        {
            return true;
        }

        return parameterDefinition.IsIn == parameterInfo.IsIn
               && parameterDefinition.IsOut == parameterInfo.IsOut;
    }

    private static MethodInfo CloseRuntimeGenericMethod(MethodReference methodReference, MethodInfo methodInfo,
        RuntimeGenericContext genericContext)
    {
        if (methodReference is not GenericInstanceMethod genericInstanceMethod)
        {
            return methodInfo;
        }

        if (!methodInfo.IsGenericMethodDefinition)
        {
            return methodInfo.IsGenericMethod ? methodInfo : null;
        }

        var runtime_method_arguments = genericInstanceMethod.GenericArguments
            .Select(argument => ResolveRuntimeType(argument, genericContext))
            .ToArray();
        if (runtime_method_arguments.Any(argument => argument == null))
        {
            return null;
        }

        try
        {
            return methodInfo.MakeGenericMethod(runtime_method_arguments);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool RuntimeMethodMatches(MethodReference methodReference, MethodBase methodBase,
        bool requireParameterDirection = true)
    {
        if (methodBase == null || methodBase.Name != methodReference.Name) return false;

        var runtime_generic_arity = GetMethodGenericArity(methodBase);
        if (runtime_generic_arity != GetMethodGenericArity(methodReference)) return false;

        var generic_context = CreateRuntimeGenericContext(methodReference.DeclaringType, methodReference);
        if (methodReference is GenericInstanceMethod generic_instance_method)
        {
            if (methodBase is not MethodInfo generic_runtime_method
                || !generic_runtime_method.IsGenericMethod
                || generic_runtime_method.IsGenericMethodDefinition)
            {
                return false;
            }

            var runtime_method_arguments = generic_runtime_method.GetGenericArguments();
            if (generic_instance_method.GenericArguments.Count != runtime_method_arguments.Length)
            {
                return false;
            }

            for (var i = 0; i < runtime_method_arguments.Length; i++)
            {
                if (!RuntimeTypeMatches(generic_instance_method.GenericArguments[i], runtime_method_arguments[i], generic_context))
                {
                    return false;
                }
            }
        }

        if (methodBase is MethodInfo runtime_method
            && !RuntimeTypeMatches(methodReference.ReturnType, runtime_method.ReturnType, generic_context))
        {
            return false;
        }

        var reference_parameters = methodReference.Parameters;
        var runtime_parameters = methodBase.GetParameters();
        if (reference_parameters.Count != runtime_parameters.Length) return false;

        for (int i = 0; i < reference_parameters.Count; i++)
        {
            if (!RuntimeParameterMatches(reference_parameters[i], runtime_parameters[i], generic_context,
                    requireParameterDirection))
            {
                return false;
            }
        }

        return true;
    }

    private static MethodBase ResolveRuntimeMethodCandidate(MethodReference methodReference,
        IEnumerable<MethodBase> candidates)
    {
        var exact_matches = candidates
            .Where(candidate => candidate != null && RuntimeMethodMatches(methodReference, candidate))
            .Take(2)
            .ToList();
        if (exact_matches.Count == 1)
        {
            return exact_matches[0];
        }

        if (exact_matches.Count > 1)
        {
            return null;
        }

        var relaxed_matches = candidates
            .Where(candidate => candidate != null && RuntimeMethodMatches(methodReference, candidate, false))
            .Take(2)
            .ToList();
        return relaxed_matches.Count == 1
            ? relaxed_matches[0]
            : null;
    }

    private static bool RuntimeFieldMatches(FieldReference fieldReference, FieldInfo fieldInfo)
    {
        if (fieldInfo == null || fieldInfo.Name != fieldReference.Name) return false;
        return RuntimeTypeMatches(fieldReference.FieldType, fieldInfo.FieldType,
            CreateRuntimeGenericContext(fieldReference.DeclaringType));
    }

    private static Type ResolveRuntimeThisType(MethodDefinition methodDefinition)
    {
        if (methodDefinition.IsStatic) return null;

        var declaringType = ResolveRuntimeType(methodDefinition.DeclaringType);
        if (declaringType == null) return null;

        return declaringType.IsValueType ? declaringType.MakeByRefType() : declaringType;
    }

    private static Type EnsureClosedRuntimeType(Type runtimeType, string context)
    {
        if (runtimeType == null)
        {
            throw new InvalidOperationException($"Failed to resolve runtime type for {context}");
        }

        if (runtimeType.ContainsGenericParameters)
        {
            throw new InvalidOperationException($"Resolved open runtime type {runtimeType} for {context}");
        }

        return runtimeType;
    }

    private static MemberInfo EnsureClosedRuntimeMember(MemberInfo memberInfo, string context)
    {
        if (memberInfo == null)
        {
            throw new InvalidOperationException($"Failed to resolve runtime member for {context}");
        }

        switch (memberInfo)
        {
            case MethodBase methodBase when methodBase.ContainsGenericParameters
                                            || methodBase.DeclaringType?.ContainsGenericParameters == true:
                throw new InvalidOperationException($"Resolved open runtime method {methodBase} for {context}");
            case FieldInfo fieldInfo when fieldInfo.FieldType.ContainsGenericParameters
                                         || fieldInfo.DeclaringType?.ContainsGenericParameters == true:
                throw new InvalidOperationException($"Resolved open runtime field {fieldInfo} for {context}");
        }

        return memberInfo;
    }

    private static MethodInfo ResolveOldRuntimeMethod(MethodDefinition oldMethodDefinition)
    {
        return _mod?.GetType().Assembly.ManifestModule.ResolveMethod(oldMethodDefinition.MetadataToken.ToInt32()) as MethodInfo;
    }

    private static FieldInfo ResolveOldRuntimeField(FieldDefinition oldFieldDefinition)
    {
        return _mod?.GetType().Assembly.ManifestModule.ResolveField(oldFieldDefinition.MetadataToken.ToInt32()) as FieldInfo;
    }

    private static MethodInfo ResolveNewRuntimeMethod(MethodDefinition newMethodDefinition)
    {
        return _new_runtime_assembly.Value.ManifestModule.ResolveMethod(newMethodDefinition.MetadataToken.ToInt32()) as MethodInfo;
    }

    private static MemberInfo MatchMethodReferenceOnType(MethodReference methodReference,
        RuntimeGenericContext generic_context, Type declaring_runtime_type)
    {
        if (declaring_runtime_type == null) return null;
        try
        {
            if (methodReference.Name == ".ctor" || methodReference.Name == ".cctor")
            {
                return ResolveRuntimeMethodCandidate(
                    methodReference,
                    declaring_runtime_type.GetConstructors(BindingFlags.Instance | BindingFlags.Static |
                                                           BindingFlags.Public | BindingFlags.NonPublic)
                        .Cast<MethodBase>()
                );
            }

            return ResolveRuntimeMethodCandidate(
                methodReference,
                declaring_runtime_type.GetMethods(BindingFlags.Instance | BindingFlags.Static |
                                                  BindingFlags.Public | BindingFlags.NonPublic)
                    .Select(method => CloseRuntimeGenericMethod(methodReference, method, generic_context))
                    .Cast<MethodBase>()
            );
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static FieldInfo MatchFieldReferenceOnType(FieldReference fieldReference, Type declaring_runtime_type)
    {
        var current_type = declaring_runtime_type;
        while (current_type != null)
        {
            var runtime_field = current_type
                .GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                           BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(field => RuntimeFieldMatches(fieldReference, field));
            if (runtime_field != null)
            {
                return runtime_field;
            }

            current_type = current_type.BaseType;
        }

        return null;
    }

    /// <summary>
    ///     Warns when the changed body of a hotfixable async/iterator method lives only in its
    ///     compiler-generated state machine and the method stub itself did not change - such
    ///     changes cannot be hotfixed and silently keeping the old body would be confusing.
    /// </summary>
    private static bool HasChangedAsyncStateMachines(List<MethodDefinition> methodDefinitions,
        List<MethodDefinition> changedRoots)
    {
        bool changed = false;
        foreach (var generated in methodDefinitions)
        {
            if (!generated.HasBody || !IsCompilerGenerated(generated)) continue;
            var state_machine_type = generated.DeclaringType;
            var type_name = state_machine_type?.Name;
            if (type_name == null || !type_name.StartsWith("<")) continue;
            var d_index = type_name.IndexOf(">d__", StringComparison.Ordinal);
            if (d_index <= 1) continue;
            if (generated.Name != "MoveNext") continue;

            var owner_name = type_name.Substring(1, d_index - 1);
            var owner = state_machine_type.DeclaringType?.Methods
                .FirstOrDefault(x => x.Name == owner_name && IsHotfixable(x));
            if (owner == null || changedRoots.Contains(owner)) continue;
            if (!TryGetOldMethod(generated, out var oldGenerated)
                || !HasMethodBodyChanged(oldGenerated, generated)) continue;

            changed = true;
            LogService.LogWarning(
                $"[Hotfix] {owner.FullName} changed but its body lives in a compiler-generated state machine; " +
                "it cannot be hotfixed this session - restart required.");
        }
        return changed;
    }

    private static bool TryGetOldMethod(MethodDefinition methodDefinition, out MethodDefinition oldMethodDefinition)
    {
        return _old_method_definitions_by_identity.TryGetValue(GetMethodIdentity(methodDefinition), out oldMethodDefinition);
    }

    private static bool TryGetOldField(FieldReference fieldReference, out FieldDefinition oldFieldDefinition)
    {
        return _old_field_definitions_by_identity.TryGetValue(GetFieldIdentity(fieldReference), out oldFieldDefinition);
    }

    private static bool HasMethodBodyChanged(MethodDefinition oldMethodDefinition, MethodDefinition newMethodDefinition)
    {
        if (!oldMethodDefinition.HasBody || !newMethodDefinition.HasBody)
        {
            return oldMethodDefinition.HasBody != newMethodDefinition.HasBody;
        }

        return GetMethodBodyFingerprint(oldMethodDefinition) != GetMethodBodyFingerprint(newMethodDefinition);
    }

    private static string GetMethodBodyFingerprint(MethodDefinition methodDefinition)
    {
        var builder = new StringBuilder();
        builder.Append("init:");
        builder.Append(methodDefinition.Body.InitLocals ? '1' : '0');
        builder.AppendLine();

        foreach (var variable in methodDefinition.Body.Variables)
        {
            builder.Append("local:");
            builder.Append(GetTypeIdentity(variable.VariableType));
            builder.AppendLine();
        }

        var instructions = methodDefinition.Body.Instructions;
        foreach (var instruction in instructions)
        {
            builder.Append("inst:");
            builder.Append(instruction.OpCode);
            builder.Append('|');
            builder.Append(GetOperandFingerprint(instruction, instructions));
            builder.AppendLine();
        }

        foreach (var handler in methodDefinition.Body.ExceptionHandlers)
        {
            builder.Append("eh:");
            builder.Append(handler.HandlerType);
            builder.Append('|');
            builder.Append(GetInstructionIndex(instructions, handler.TryStart));
            builder.Append('|');
            builder.Append(GetInstructionIndex(instructions, handler.TryEnd));
            builder.Append('|');
            builder.Append(GetInstructionIndex(instructions, handler.HandlerStart));
            builder.Append('|');
            builder.Append(GetInstructionIndex(instructions, handler.HandlerEnd));
            builder.Append('|');
            builder.Append(GetInstructionIndex(instructions, handler.FilterStart));
            builder.Append('|');
            builder.Append(GetTypeIdentity(handler.CatchType));
            builder.AppendLine();
        }

        return builder.ToString();
    }

    private static string GetOperandFingerprint(Instruction instruction, Mono.Collections.Generic.Collection<Instruction> instructions)
    {
        return instruction.Operand switch
        {
            null => string.Empty,
            Instruction targetInstruction => $"target:{GetInstructionIndex(instructions, targetInstruction)}",
            Instruction[] targetInstructions => $"targets:{string.Join(",", targetInstructions.Select(target => GetInstructionIndex(instructions, target)))}",
            MethodReference methodReference => $"method:{GetMethodIdentity(methodReference)}",
            FieldReference fieldReference => $"field:{GetFieldIdentity(fieldReference)}",
            TypeReference typeReference => $"type:{GetTypeIdentity(typeReference)}",
            ParameterDefinition parameterDefinition => $"param:{parameterDefinition.Index}:{GetTypeIdentity(parameterDefinition.ParameterType)}",
            VariableReference variableReference => $"var:{variableReference.Index}:{GetTypeIdentity(variableReference.VariableType)}",
            Mono.Cecil.CallSite callSite => $"callsite:{GetTypeIdentity(callSite.ReturnType)}({string.Join(",", callSite.Parameters.Select(parameter => GetTypeIdentity(parameter.ParameterType)))})",
            string stringValue => $"string:{stringValue}",
            _ => instruction.Operand.ToString()
        };
    }

    private static int GetInstructionIndex(Mono.Collections.Generic.Collection<Instruction> instructions, Instruction instruction)
    {
        if (instruction == null) return -1;
        return instructions.IndexOf(instruction);
    }

    private static MemberInfo ResolveRuntimeMember(MemberReference memberReference)
    {
        switch (memberReference)
        {
            case MethodReference methodReference:
            {
                var generic_context = CreateRuntimeGenericContext(methodReference.DeclaringType, methodReference);
                MethodDefinition resolvedMethod = null;
                try
                {
                    resolvedMethod = methodReference.Resolve();
                }
                catch (Exception)
                {
                    // ignored
                }

                if (resolvedMethod != null
                    && _generated_methods_by_definition.TryGetValue(resolvedMethod, out var generatedMethod))
                {
                    return generatedMethod;
                }

                var is_generic_instance_reference = methodReference.DeclaringType is GenericInstanceType
                                                    || methodReference is GenericInstanceMethod;
                // The compiled mod keeps its assembly name across hot reloads; module identity (not
                // assembly name) decides whether a metadata token resolves against the loaded old
                // assembly. Tokens of the freshly compiled assembly belong to the new one.
                var resolved_in_old_module = resolvedMethod != null
                                             && resolvedMethod.Module == _old_assembly_definition.MainModule;
                if (resolved_in_old_module
                    && !is_generic_instance_reference
                    && !resolvedMethod.HasGenericParameters
                    && !resolvedMethod.DeclaringType.HasGenericParameters
                    && TryGetOldMethod(resolvedMethod, out var oldMethodDefinition))
                {
                    var old_runtime_method = ResolveOldRuntimeMethod(oldMethodDefinition);
                    if (old_runtime_method != null) return old_runtime_method;
                }

                // Prefer the loaded type to retain its static state and live instances.
                // An instance member of the new type cannot receive an instance of the old type.
                var declaring_runtime_type = ResolveRuntimeType(methodReference.DeclaringType, generic_context);
                var member = MatchMethodReferenceOnType(methodReference, generic_context, declaring_runtime_type);
                if (member != null) return member;
                var resolved_in_new_module = resolvedMethod?.Module == _new_module;
                if (resolved_in_new_module)
                {
                    if (methodReference.HasThis && declaring_runtime_type?.Assembly == _mod.GetType().Assembly) return null;
                    var new_declaring_type = _new_runtime_assembly.Value.GetType(
                        ToReflectionTypeName(methodReference.DeclaringType.FullName));
                    if (new_declaring_type != null && new_declaring_type != declaring_runtime_type)
                    {
                        member = MatchMethodReferenceOnType(methodReference, generic_context, new_declaring_type);
                    }
                }

                if (member != null) return member;

                try
                {
                    if (resolvedMethod != null)
                    {
                        // The fresh assembly shares its name with the old one; route new-module
                        // tokens to the freshly loaded assembly explicitly.
                        var target_assembly = resolved_in_new_module ? _new_runtime_assembly.Value
                            : FindLoadedAssembly(resolvedMethod.Module.Assembly.Name.Name);
                        return target_assembly?.ManifestModule.ResolveMethod(resolvedMethod.MetadataToken.ToInt32()) as MemberInfo;
                    }
                }
                catch (Exception)
                {
                    // ignored
                }

                return null;
            }
            case FieldReference fieldReference:
            {
                var generic_context = CreateRuntimeGenericContext(fieldReference.DeclaringType);
                FieldDefinition resolvedField = null;
                try
                {
                    resolvedField = fieldReference.Resolve();
                }
                catch (Exception)
                {
                    // ignored
                }

                var resolved_in_old_module = resolvedField != null
                                             && resolvedField.Module == _old_assembly_definition.MainModule;
                if (resolved_in_old_module
                    && TryGetOldField(fieldReference, out var oldFieldDefinition))
                {
                    var old_runtime_field = ResolveOldRuntimeField(oldFieldDefinition);
                    if (old_runtime_field != null) return old_runtime_field;
                }

                var declaring_runtime_type = ResolveRuntimeType(fieldReference.DeclaringType, generic_context);
                var runtime_field = MatchFieldReferenceOnType(fieldReference, declaring_runtime_type);
                if (runtime_field != null) return runtime_field;
                var resolved_in_new_module = resolvedField?.Module == _new_module;
                if (resolved_in_new_module)
                {
                    if (!resolvedField.IsStatic && declaring_runtime_type?.Assembly == _mod.GetType().Assembly) return null;
                    var new_declaring_type = _new_runtime_assembly.Value.GetType(
                        ToReflectionTypeName(fieldReference.DeclaringType.FullName));
                    if (new_declaring_type != null && new_declaring_type != declaring_runtime_type)
                    {
                        runtime_field = MatchFieldReferenceOnType(fieldReference, new_declaring_type);
                    }
                }

                if (runtime_field != null) return runtime_field;

                try
                {
                    if (resolvedField != null)
                    {
                        var target_assembly = resolved_in_new_module ? _new_runtime_assembly.Value
                            : FindLoadedAssembly(resolvedField.Module.Assembly.Name.Name);
                        return target_assembly?.ManifestModule.ResolveField(resolvedField.MetadataToken.ToInt32()) as MemberInfo;
                    }
                }
                catch (Exception)
                {
                    // ignored
                }

                return null;
            }
            default:
                return null;
        }
    }

    private static HashSet<MethodDefinition> CollectHotfixTargets(IEnumerable<MethodDefinition> methodDefinitions)
    {
        var targets = new HashSet<MethodDefinition>();
        var queue = new Queue<MethodDefinition>(methodDefinitions.Where(IsHotfixable));

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!targets.Add(current)) continue;
            if (!current.HasBody) continue;

            foreach (var instruction in current.Body.Instructions)
            {
                if (instruction.Operand is not MethodReference methodReference) continue;

                MethodDefinition resolvedMethod;
                try
                {
                    resolvedMethod = methodReference.Resolve();
                }
                catch (Exception)
                {
                    continue;
                }

                if (resolvedMethod == null || resolvedMethod.IsConstructor || !resolvedMethod.HasBody) continue;
                if (resolvedMethod.Module.Assembly.Name.Name != current.Module.Assembly.Name.Name) continue;
                if (!IsCompilerGenerated(resolvedMethod)) continue;

                queue.Enqueue(resolvedMethod);
            }
        }

        return targets;
    }

    private static void InitializeOpcodeMap()
    {
        foreach (var field in typeof(OpCodes).GetFields())
        {
            if (field.FieldType != typeof(System.Reflection.Emit.OpCode)) continue;
            var op_code = (System.Reflection.Emit.OpCode)field.GetValue(null);
            try
            {
                _op_code_map.Add(
                    (OpCode)typeof(Mono.Cecil.Cil.OpCodes).GetField(field.Name).GetValue(null)
                    , op_code);
            }
            catch (Exception)
            {
                // Ignored, some opcodes are invalid, useful opcodes are added manually below
                //LogService.LogError($"Failed to initialize opcode map for {field.Name}");
                //LogService.LogError(e.Message);
                //LogService.LogError(e.StackTrace);
            }
        }

        _op_code_map.Add(Mono.Cecil.Cil.OpCodes.Stelem_Any, OpCodes.Stelem);
        _op_code_map.Add(Mono.Cecil.Cil.OpCodes.Ldelem_Any, OpCodes.Ldelem);
        _op_code_map.Add(Mono.Cecil.Cil.OpCodes.Tail, OpCodes.Tailcall);
    }

    private static bool HasCompatibleInstanceLayout(IEnumerable<TypeDefinition> newTypes)
    {
        var originals = EnumerateTypesRecursive(_old_assembly_definition.MainModule.Types)
            .ToDictionary(type => type.FullName);
        foreach (var type in newTypes)
        {
            if (!originals.TryGetValue(type.FullName, out var original)) continue;
            var oldFields = original.Fields.Where(field => !field.IsStatic)
                .Select(field => (GetFieldIdentity(field), field.Offset, field.IsInitOnly));
            var newFields = type.Fields.Where(field => !field.IsStatic)
                .Select(field => (GetFieldIdentity(field), field.Offset, field.IsInitOnly));
            if (original.BaseType?.FullName == type.BaseType?.FullName &&
                original.ClassSize == type.ClassSize && original.PackingSize == type.PackingSize &&
                original.IsExplicitLayout == type.IsExplicitLayout &&
                original.IsSequentialLayout == type.IsSequentialLayout && oldFields.SequenceEqual(newFields))
                continue;

            LogService.LogWarning($"[Hotfix] Instance layout changed for {type.FullName}. Restart required.");
            return false;
        }

        return true;
    }

    internal static bool PatchHotfixMethodsNT(Func<bool> finish)
    {
        if (_op_code_map.Count == 0) InitializeOpcodeMap();

        var assembly_bytes = File.ReadAllBytes(_new_compiled_dll_path);
        var pdb_bytes = File.ReadAllBytes(_new_compiled_pdb_path);
        using var f_stream = new MemoryStream(assembly_bytes);
        using var p_stream = new MemoryStream(pdb_bytes);
        using var assembly_definition = AssemblyDefinition.ReadAssembly(f_stream, new ReaderParameters
        {
            ReadSymbols = true,
            SymbolStream = p_stream,
            SymbolReaderProvider = new PdbReaderProvider()
        });

        var types = EnumerateTypesRecursive(assembly_definition.MainModule.Types);
        if (!HasCompatibleInstanceLayout(types)) return false;

        var methods = types.SelectMany(type => type.Methods).Where(method => method.HasBody).ToList();
        var rebuiltMethods = methods.ToDictionary(GetMethodIdentity);
        foreach (var entry in _old_method_definitions_by_identity)
        {
            var original = entry.Value;
            if (!original.HasBody || !IsHotfixable(original)) continue;
            if (rebuiltMethods.TryGetValue(entry.Key, out var rebuilt) && rebuilt.IsStatic == original.IsStatic) continue;
            LogService.LogWarning($"[Hotfix] Signature changed for {original.FullName}. Restart required.");
            return false;
        }

        var changed = methods.Where(IsHotfixable)
            .Where(method => !TryGetOldMethod(method, out var original) || HasMethodBodyChanged(original, method))
            .ToList();
        if (HasChangedAsyncStateMachines(methods, changed)) return false;

        var replacements = new Dictionary<MethodInfo, MethodDefinition>();
        var targets = new List<MethodDefinition>();
        _new_module = assembly_definition.MainModule;
        _new_runtime_assembly = new Lazy<Assembly>(() => Assembly.Load(assembly_bytes, pdb_bytes));
        foreach (var method in CollectHotfixTargets(changed))
        {
            if (IsGenericHotfixUnsupported(method))
            {
                LogService.LogWarning($"[Hotfix] Cannot patch generic method {method.FullName}. Restart required.");
                return false;
            }
            if (TryGetOldMethod(method, out var original))
            {
                if (!HasMethodBodyChanged(original, method)) continue;
                var source = ResolveOldRuntimeMethod(original);
                if (source == null)
                {
                    LogService.LogWarning($"[Hotfix] Cannot resolve the loaded method {method.FullName}. Restart required.");
                    return false;
                }
                replacements.Add(source, method);
            }
            else if (_mod.GetType().Assembly.GetType(ToReflectionTypeName(method.DeclaringType.FullName)) == null)
            {
                LogService.LogWarning($"[Hotfix] Method {method.FullName} belongs to a new type. Restart required.");
                return false;
            }
            targets.Add(method);
        }

        var generated = GenerateHotfixMethods(targets);
        foreach (var method in targets)
        {
            if (generated.ContainsKey(method)) continue;
            // A single static target can use the compiled body when emission fails. Other
            // generated bodies may already refer to the failed method in a multi-target batch.
            if (targets.Count == 1 && method.IsStatic
                && replacements.FirstOrDefault(entry => entry.Value == method).Key is { } original
                && ResolveNewRuntimeMethod(method) is { } replacement && original.ReturnType == replacement.ReturnType
                && original.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(replacement.GetParameters().Select(parameter => parameter.ParameterType)))
            {
                generated.Add(method, replacement);
                continue;
            }

            LogService.LogWarning($"[Hotfix] Could not stage {method.FullName}. Restart required.");
            return false;
        }

        return ApplyReplacements(replacements, generated, finish);
    }

    private static bool ApplyReplacements(Dictionary<MethodInfo, MethodDefinition> replacements,
        Dictionary<MethodDefinition, MethodInfo> generated, Func<bool> finish)
    {
        var loaded = _mod.GetType().Assembly;
        if (!_active_patches.TryGetValue(loaded, out var previous)) previous = new List<Detour>();
        var staged = new List<Detour>();
        bool committed = false;
        try
        {
            foreach (var replacement in replacements)
                staged.Add(new Detour(replacement.Key, generated[replacement.Value],
                    new DetourConfig { ManualApply = true }));

            foreach (var detour in previous) detour.Undo();
            foreach (var detour in staged)
            {
                detour.Apply();
                if (!detour.IsApplied) throw new InvalidOperationException("A hot-reload detour was rejected.");
            }

            if (finish != null && !finish()) return false;
            if (staged.Count == 0) _active_patches.Remove(loaded);
            else _active_patches[loaded] = staged;
            committed = true;
            return true;
        }
        finally
        {
            if (committed)
            {
                DisposeDetours(previous);
            }
            else
            {
                DisposeDetours(staged);
                foreach (var detour in previous)
                {
                    try
                    {
                        if (detour.IsApplied) continue;
                        detour.Apply();
                        if (!detour.IsApplied) LogService.LogError("[Hotfix] Failed to restore a previous detour.");
                    }
                    catch (Exception error)
                    {
                        LogService.LogError($"[Hotfix] Failed to restore a previous detour: {error}");
                    }
                }
            }
        }
    }

    private static void DisposeDetours(IEnumerable<Detour> detours)
    {
        foreach (var detour in detours)
        {
            try { detour.Dispose(); }
            catch (Exception error) { LogService.LogError($"[Hotfix] Failed to dispose a detour: {error}"); }
        }
    }

    private static Type[] GetGeneratedParameterTypes(MethodDefinition methodDefinition)
    {
        var parameter_types = new List<Type>(methodDefinition.Parameters.Count + (methodDefinition.IsStatic ? 0 : 1));
        if (!methodDefinition.IsStatic)
        {
            parameter_types.Add(EnsureClosedRuntimeType(
                ResolveRuntimeThisType(methodDefinition),
                $"this parameter of {methodDefinition.FullName}"
            ));
        }

        foreach (var parameter in methodDefinition.Parameters)
        {
            parameter_types.Add(EnsureClosedRuntimeType(
                ResolveRuntimeType(parameter.ParameterType),
                $"parameter type {parameter.ParameterType.FullName} of {methodDefinition.FullName}"
            ));
        }

        return parameter_types.ToArray();
    }

    private static Module ResolveHotfixAccessModule(MethodDefinition methodDefinition)
    {
        if (TryGetOldMethod(methodDefinition, out var old_method_definition))
        {
            var old_runtime_method = ResolveOldRuntimeMethod(old_method_definition);
            if (old_runtime_method != null)
            {
                return old_runtime_method.Module;
            }
        }

        var declaring_type = ResolveRuntimeType(methodDefinition.DeclaringType);
        if (declaring_type != null)
        {
            return declaring_type.Module;
        }

        return _mod?.GetType().Assembly.ManifestModule
               ?? typeof(ModReloadUtils).Module;
    }

    private static Dictionary<MethodDefinition, MethodInfo> GenerateHotfixMethods(IReadOnlyCollection<MethodDefinition> methodDefinitions)
    {
        _generated_methods_by_definition.Clear();
        int method_index = 0;
        foreach (var method_definition in methodDefinitions)
        {
            try
            {
                var return_type = EnsureClosedRuntimeType(
                    ResolveRuntimeType(method_definition.ReturnType),
                    $"return type of {method_definition.FullName}"
                );
                var parameter_types = GetGeneratedParameterTypes(method_definition);
                var dynamic_method = new DynamicMethod(
                    $"Hotfix_{method_index++}",
                    return_type,
                    parameter_types
                    , ResolveHotfixAccessModule(method_definition)
                    , true
                );
                dynamic_method.InitLocals = method_definition.Body.InitLocals;

                _generated_methods_by_definition[method_definition] = dynamic_method;
            }
            catch (Exception e)
            {
                LogService.LogWarning(
                    $"Skip hotfix method {method_definition.FullName}: failed to prepare signature ({e.Message})");
            }
        }

        foreach (var generated_method in _generated_methods_by_definition.ToList())
        {
            try
            {
                EmitMethodBody(generated_method.Key, ((DynamicMethod)generated_method.Value).GetILGenerator());
            }
            catch (Exception e)
            {
                LogService.LogWarning(
                    $"Skip hotfix method {generated_method.Key.FullName}: cannot emit body, a restart is required " +
                    $"for this method to take effect ({e.InnerException?.Message ?? e.Message})");
                _generated_methods_by_definition.Remove(generated_method.Key);
            }
        }

        return _generated_methods_by_definition;
    }

    private static void EmitMethodBody(MethodDefinition methodDefinition, ILGenerator il)
    {
        if (methodDefinition.Body.HasExceptionHandlers)
            throw new NotSupportedException("Emitting exception handlers for live methods requires a restart.");

        var local_builders = new LocalBuilder[methodDefinition.Body.Variables.Count];
        foreach (var local_var in methodDefinition.Body.Variables)
        {
            var local_type = EnsureClosedRuntimeType(
                ResolveRuntimeType(local_var.VariableType),
                $"local {local_var.Index}:{local_var.VariableType.FullName} of {methodDefinition.FullName}"
            );
            local_builders[local_var.Index] = il.DeclareLocal(local_type, local_var.IsPinned);
        }

        var labels = new Dictionary<Instruction, Label>();
        // Track labels
        foreach (var inst in methodDefinition.Body.Instructions)
        {
            if (inst.Operand is Instruction opinst)
            {
                labels[opinst] = il.DefineLabel();
            }
            else if (inst.Operand is Instruction[] opinsts)
            {
                foreach (var label_inst in opinsts)
                {
                    labels[label_inst] = il.DefineLabel();
                }
            }
        }

        try
        {
            for (var instruction_index = 0; instruction_index < methodDefinition.Body.Instructions.Count; instruction_index++)
            {
                var inst = methodDefinition.Body.Instructions[instruction_index];
                try
                {
                if (labels.TryGetValue(inst, out var label))
                {
                    il.MarkLabel(label);
                }

                var op_code = _op_code_map[inst.OpCode];

                if (inst.Operand == null)
                {
                    il.Emit(op_code);
                    continue;
                }

                if (inst.Operand is Instruction)
                {
                    il.Emit(op_code, labels[(Instruction)inst.Operand]);
                    continue;
                }

                var operand_type = inst.Operand.GetType();


                if (inst.Operand is TypeReference type_reference)
                {
                    var resolved_type = EnsureClosedRuntimeType(
                        ResolveRuntimeType(type_reference),
                        $"type operand {type_reference.FullName} in {methodDefinition.FullName}"
                    );
                    il.Emit(op_code, resolved_type);
                }
                else if (inst.Operand is MemberReference member_reference)
                {
                    var resolved = EnsureClosedRuntimeMember(
                        ResolveRuntimeMember(member_reference),
                        $"{member_reference.FullName} in {methodDefinition.FullName}"
                    );

                    operand_type = resolved switch
                    {
                        ConstructorInfo => typeof(ConstructorInfo),
                        MethodInfo => typeof(MethodInfo),
                        FieldInfo => typeof(FieldInfo),
                        _ => resolved.GetType()
                    };
                    if (!_emit_method_cache.TryGetValue(operand_type, out var emit_method))
                    {
                        emit_method = AccessTools.Method(typeof(ILGenerator), "Emit",
                            new Type[]
                            {
                                typeof(System.Reflection.Emit.OpCode), operand_type
                            });
                        _emit_method_cache[operand_type] = emit_method;
                    }

                    if (emit_method == null)
                    {
                        throw new Exception($"Failed to get emit method for {operand_type.FullName}");
                    }

                    emit_method.Invoke(il, new object[] { op_code, resolved });
                }
                else if (inst.Operand is VariableReference variable_reference)
                {
                    if (variable_reference.Index < 0 || variable_reference.Index >= local_builders.Length)
                    {
                        throw new InvalidOperationException(
                            $"Invalid local index {variable_reference.Index} for {methodDefinition.FullName}");
                    }

                    il.Emit(op_code, local_builders[variable_reference.Index]);
                }
                else if (inst.Operand is Instruction[] jump_to_insts)
                {
                    // switch
                    Label[] switch_labels = new Label[jump_to_insts.Length];
                    for (int i = 0; i < jump_to_insts.Length; i++)
                    {
                        switch_labels[i] = labels[jump_to_insts[i]];
                    }

                    il.Emit(OpCodes.Switch, switch_labels);
                }
                else if (inst.Operand is ParameterDefinition parameter_definition)
                {
                    var parameter_index = methodDefinition.IsStatic
                        ? parameter_definition.Index
                        : parameter_definition.Index + 1;
                    il.Emit(op_code, parameter_index);
                }
                else
                {
                    if (!_emit_method_cache.TryGetValue(operand_type, out var emit_method))
                    {
                        emit_method = AccessTools.Method(typeof(ILGenerator), "Emit",
                            new Type[]
                            {
                                typeof(System.Reflection.Emit.OpCode), operand_type
                            });
                        _emit_method_cache[operand_type] = emit_method;
                    }

                    if (emit_method == null)
                    {
                        throw new Exception($"Failed to get emit method for {operand_type.FullName}");
                    }

                    try
                    {
                        emit_method.Invoke(il, new object[] { op_code, inst.Operand });
                    }
                    catch (TargetInvocationException) when (inst.Operand is sbyte)
                    {
                        il.Emit(op_code, unchecked((byte)(sbyte)inst.Operand));
                    }
                }
                }
                catch (Exception instructionException)
                {
                    throw new InvalidOperationException(
                        $"Failed to emit instruction #{instruction_index} {inst.OpCode} {GetOperandFingerprint(inst, methodDefinition.Body.Instructions)} in {methodDefinition.FullName}",
                        instructionException);
                }
            }
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"Failed to emit method body for {methodDefinition.FullName}", e);
        }
    }

    internal static bool Reload()
    {
        try
        {
            _mod.Reload();
        }
        catch (Exception e)
        {
            LogService.LogError(e.Message);
            LogService.LogError(e.StackTrace);
            return false;
        }

        return true;
    }
}
