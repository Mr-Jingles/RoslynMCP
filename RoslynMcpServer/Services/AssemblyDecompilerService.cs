using Microsoft.Extensions.Logging;
using RoslynMcpServer.Models;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;

namespace RoslynMcpServer.Services
{
    /// <summary>
    /// Performs a "rough decompile" of .NET assemblies using System.Reflection:
    /// types, members and signatures are read from metadata without executing any
    /// code (the assembly is loaded into an isolated MetadataLoadContext).
    /// Method bodies are not available — reflection only exposes signatures.
    /// </summary>
    public class AssemblyDecompilerService
    {
        private const int MaxTypes = 200;
        private const int MaxMembersPerType = 150;

        private readonly ILogger<AssemblyDecompilerService> _logger;

        public AssemblyDecompilerService(ILogger<AssemblyDecompilerService> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Resolves the target assembly (direct path, relative to the solution,
        /// anywhere under the solution folder, or in the NuGet global packages
        /// folder) and decompiles it.
        /// </summary>
        public Task<DecompiledAssembly?> DecompileAsync(string solutionPath, string fileToDecompile)
        {
            if (string.IsNullOrWhiteSpace(fileToDecompile))
                throw new ArgumentException("An assembly name or path is required.", nameof(fileToDecompile));

            var assemblyFile = ResolveAssemblyFile(solutionPath, fileToDecompile);
            _logger.LogInformation("Rough-decompiling assembly: {AssemblyFile}", assemblyFile);

            using var context = CreateLoadContext(Path.GetDirectoryName(assemblyFile)!);
            Assembly assembly;
            try
            {
                assembly = context.LoadFromAssemblyPath(assemblyFile);
            }
            catch (BadImageFormatException ex)
            {
                throw new ArgumentException(
                    $"'{Path.GetFileName(assemblyFile)}' is not a .NET assembly that can be inspected: {ex.Message}",
                    nameof(fileToDecompile), ex);
            }

            return Task.FromResult(BuildModel(assembly, assemblyFile));
        }

        #region Assembly resolution

        private static string ResolveAssemblyFile(string solutionPath, string fileToDecompile)
        {
            // 1) Already an existing path (absolute or relative to the CWD).
            if (LooksLikePath(fileToDecompile))
            {
                var direct = Path.GetFullPath(fileToDecompile);
                if (File.Exists(direct)) return direct;

                // 2) Relative to the solution directory.
                if (!string.IsNullOrWhiteSpace(solutionPath) && File.Exists(solutionPath))
                {
                    var relative = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(solutionPath))!, fileToDecompile);
                    if (File.Exists(relative)) return relative;
                }

                throw new FileNotFoundException($"Assembly file not found: {fileToDecompile}", fileToDecompile);
            }

            // 3) Treat it as an assembly/file name and search the solution folder.
            var fileName = EnsureExtension(fileToDecompile);
            if (!string.IsNullOrWhiteSpace(solutionPath) && File.Exists(solutionPath))
            {
                var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
                var found = SearchDirectoryForFile(solutionDir, fileName);
                if (found != null) return found;
            }

            // 4) Fall back to the NuGet global packages folder.
            var nugetHit = FindInNuGetPackages(StripExtension(fileToDecompile));
            if (nugetHit != null) return nugetHit;

            throw new FileNotFoundException(
                $"Could not find an assembly named '{fileToDecompile}' — searched the solution folder and the NuGet packages folder. " +
                "Pass a full path to the .dll/.exe instead.", fileToDecompile);
        }

        private static bool LooksLikePath(string value) =>
            Path.IsPathRooted(value) || value.Contains('/') || value.Contains('\\') || File.Exists(value);

        private static string EnsureExtension(string name) =>
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? name : name + ".dll";

        private static string StripExtension(string name) =>
            Path.GetExtension(name).Length > 0 ? Path.GetFileNameWithoutExtension(name) : name;

        /// <summary>Recursively searches for a file, preferring build output (bin/) folders.</summary>
        private static string? SearchDirectoryForFile(string root, string fileName)
        {
            try
            {
                var matches = Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories).ToList();
                return matches.FirstOrDefault(f => f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                       ?? matches.FirstOrDefault();
            }
            catch (Exception)
            {
                return null; // Unreadable directories are simply skipped.
            }
        }

        /// <summary>Finds the newest version of a package in the NuGet global packages folder.</summary>
        private static string? FindInNuGetPackages(string assemblyName)
        {
            try
            {
                var root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
                var packageDir = Directory.EnumerateDirectories(root, assemblyName.ToLowerInvariant(), SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (packageDir == null) return null;

                // Highest version directory first (version strings sort well enough for common schemes).
                foreach (var versionDir in Directory.EnumerateDirectories(packageDir).OrderByDescending(d => d))
                {
                    var libDir = Path.Combine(versionDir, "lib");
                    if (!Directory.Exists(libDir)) continue;

                    // Prefer the deepest TFM folder that actually contains the dll.
                    var dll = Directory.EnumerateFiles(libDir, assemblyName + ".dll", SearchOption.AllDirectories)
                                       .OrderByDescending(f => f.Length)
                                       .FirstOrDefault();
                    if (dll != null) return dll;
                }

                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        #endregion

        #region MetadataLoadContext

        /// <summary>
        /// Creates an isolated load context that can resolve BCL types plus any
        /// sibling assemblies next to the target. No code from the target runs.
        /// </summary>
        private static MetadataLoadContext CreateLoadContext(string assemblyDirectory)
        {
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

            var paths = new List<string>(Directory.GetFiles(runtimeDir, "*.dll"));
            try
            {
                foreach (var sibling in Directory.GetFiles(assemblyDirectory, "*.dll"))
                    if (!paths.Contains(sibling, StringComparer.OrdinalIgnoreCase))
                        paths.Add(sibling);
            }
            catch (Exception)
            {
                // Sibling resolution is best-effort; BCL types still resolve.
            }

            return new MetadataLoadContext(new PathAssemblyResolver(paths));
        }

        #endregion

        #region Model building

        private static DecompiledAssembly BuildModel(Assembly assembly, string filePath)
        {
            var result = new DecompiledAssembly
            {
                Name = assembly.GetName().Name ?? assembly.FullName,
                Version = assembly.GetName().Version?.ToString() ?? "",
                FilePath = filePath
            };

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                // Some types may fail to load (missing references); keep the ones that did.
                types = ex.Types.Where(t => t != null).ToArray()!;
            }

            var allTypes = types.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
            result.TypeCount = allTypes.Count;
            result.Truncated = allTypes.Count > MaxTypes;
            foreach (var type in allTypes.Take(MaxTypes))
                result.Types.Add(BuildType(type));

            return result;
        }

        private static DecompiledType BuildType(Type type)
        {
            var decompiled = new DecompiledType
            {
                FullName = type.FullName ?? type.Name,
                Namespace = type.Namespace ?? "",
                Kind = GetKind(type),
                Accessibility = GetAccessibility(type),
                BaseType = IsFrameworkBase(type) ? "" : type.BaseType?.FullName ?? ""
            };

            decompiled.Interfaces = type.GetInterfaces()
                .Select(i => i.FullName ?? i.Name)
                .Distinct()
                .OrderBy(n => n, StringComparer.Ordinal)
                .Take(20)
                .ToList();

            decompiled.Attributes = GetAttributeNames(type);

            if (decompiled.Kind == "enum")
            {
                decompiled.EnumValues.AddRange(SafeEnumValues(type));
                return decompiled; // enums have no other members worth listing
            }

            var bindingFlags = BindingFlags.Instance | BindingFlags.Static |
                              BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            try
            {
                foreach (var member in type.GetMembers(bindingFlags))
                {
                    if (decompiled.Members.Count >= MaxMembersPerType) break;

                    switch (member)
                    {
                        case ConstructorInfo ctor:
                            decompiled.Members.Add(new DecompiledMember
                            {
                                Kind = "constructor",
                                Name = type.Name,
                                Signature = $"{type.Name}({FormatParameters(ctor.GetParameters())})",
                                Accessibility = GetAccessibility(member)
                            });
                            break;

                        case MethodInfo method when !IsCompilerGenerated(method):
                            decompiled.Members.Add(new DecompiledMember
                            {
                                Kind = "method",
                                Name = method.Name,
                                Signature = BuildMethodSignature(method),
                                Accessibility = GetAccessibility(member)
                            });
                            break;

                        case PropertyInfo property when !IsCompilerGenerated(property):
                            var nameDisplay = property.Name == "Item" ? "this[...]" : property.Name;
                            decompiled.Members.Add(new DecompiledMember
                            {
                                Kind = "property",
                                Name = property.Name,
                                Signature = $"{FormatModifiers(property)}{property.PropertyType.FullName} {nameDisplay} {{ {GetAccessors(property)} }}",
                                Accessibility = GetAccessibility(member)
                            });
                            break;

                        case FieldInfo field when !IsCompilerGenerated(field):
                            var literal = "";
                            if (field.IsLiteral)
                            {
                                try { literal = $" = {Convert.ToString(field.GetRawConstantValue(), CultureInfo.InvariantCulture)}"; }
                                catch { /* keep it simple */ }
                            }
                            decompiled.Members.Add(new DecompiledMember
                            {
                                Kind = "field",
                                Name = field.Name,
                                Signature = $"{FormatModifiers(field)}{field.FieldType.FullName} {field.Name}{literal}",
                                Accessibility = GetAccessibility(member)
                            });
                            break;

                        case EventInfo @event when !IsCompilerGenerated(@event):
                            decompiled.Members.Add(new DecompiledMember
                            {
                                Kind = "event",
                                Name = @event.Name,
                                Signature = $"{FormatModifiers(@event)}{@event.EventHandlerType.FullName} {@event.Name}",
                                Accessibility = GetAccessibility(member)
                            });
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                // A single broken member should not sink the whole type.
                _ = ex;
            }

            return decompiled;
        }

        private static string BuildMethodSignature(MethodInfo method)
        {
            var name = method.Name;

            // Render operator methods with their C# symbol (op_Addition -> +).
            if (name.StartsWith("op_", StringComparison.Ordinal))
                name = OperatorSymbol(name);

            var generics = method.IsGenericMethodDefinition
                ? $"<{string.Join(", ", method.GetGenericArguments().Select(g => g.Name))}>"
                : "";

            return $"{FormatModifiers(method)}{method.ReturnType.FullName} {name}{generics}({FormatParameters(method.GetParameters())})";
        }

        private static string OperatorSymbol(string opName) => opName switch
        {
            "op_Addition" => "+",
            "op_Subtraction" => "-",
            "op_Multiplication" => "*",
            "op_Division" => "/",
            "op_Modulus" => "%",
            "op_BitwiseAnd" => "&",
            "op_BitwiseOr" => "|",
            "op_ExclusiveOr" => "^",
            "op_LeftShift" => "<<",
            "op_RightShift" => ">>",
            "op_UnaryNegation" => "-",
            "op_UnaryPlus" => "+",
            "op_LogicalNot" => "!",
            "op_OnesComplement" => "~",
            "op_Increment" => "++",
            "op_Decrement" => "--",
            "op_TrueFalse" => "(truth)",
            "op_Equality" => "==",
            "op_Inequality" => "!=",
            "op_LessThan" => "<",
            "op_GreaterThan" => ">",
            "op_LessThanOrEqual" => "<=",
            "op_GreaterThanOrEqual" => ">=",
            "op_Implicit" => "(implicit conversion)",
            "op_Explicit" => "(explicit conversion)",
            _ => opName
        };

        private static string GetKind(Type type) =>
            type.IsInterface ? "interface"
            : IsEnum(type) ? "enum"
            : IsDelegate(type) ? "delegate"
            : type.IsValueType ? "struct"
            : "class";

        /// <summary>
        /// Type identity checks against runtime types (IsSubclassOf etc.) do not work
        /// across a MetadataLoadContext boundary, so we compare names instead.
        /// </summary>
        private static bool IsEnum(Type type) => type.IsValueType && type.BaseType?.FullName == "System.Enum";

        private static bool IsDelegate(Type type)
        {
            for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
                if (baseType.FullName is "System.MulticastDelegate" or "System.Delegate")
                    return true;
            return false;
        }

        private static bool IsFrameworkBase(Type type) =>
            type.BaseType?.FullName == "System.Object";

        private static string GetAccessibility(MemberInfo member)
        {
            if (member is Type type)
            {
                if (type.IsPublic) return "public";
                if (type.IsNestedPrivate) return "private";
                if (type.IsNestedFamily) return "protected";
                if (type.IsNestedAssembly || type.IsNestedFamORAssem) return "internal";
                return "";
            }

            if (member is MethodInfo method)
            {
                if (method.IsPublic) return "public";
                if (method.IsPrivate) return "private";
                if (method.IsFamily) return "protected";
                if (method.IsAssembly) return "internal";
            }
            else if (member is PropertyInfo property)
            {
                var getMethod = property.GetGetMethod(true);
                var setMethod = property.GetSetMethod(true);
                if (getMethod != null && getMethod.IsPublic && setMethod != null && setMethod.IsPublic) return "public";
                if ((getMethod != null && getMethod.IsPrivate) || (setMethod != null && setMethod.IsPrivate)) return "private";
            }
            else if (member is FieldInfo field)
            {
                if (field.IsPublic) return "public";
                if (field.IsPrivate) return "private";
                if (field.IsFamily) return "protected";
                if (field.IsAssembly) return "internal";
            }

            return "";
        }

        private static string FormatModifiers(MemberInfo member)
        {
            var modifiers = new List<string>();
            if (member is MethodBase method)
            {
                if (method.IsStatic) modifiers.Add("static");
                if (method.IsAbstract) modifiers.Add("abstract");
                else if (method.IsVirtual && !method.IsFinal) modifiers.Add("virtual");
            }
            else if (member is FieldInfo field)
            {
                if (field.IsStatic) modifiers.Add("static");
                if (field.IsLiteral) modifiers.Add("const");
                else if (field.IsInitOnly) modifiers.Add("readonly");
            }

            return modifiers.Count > 0 ? string.Join(" ", modifiers) + " " : "";
        }

        private static string FormatParameters(ParameterInfo[] parameters) =>
            string.Join(", ", parameters.Select(p => $"{p.ParameterType.FullName} {p.Name}"));

        private static string GetAccessors(PropertyInfo property)
        {
            var accessors = new List<string>();
            if (property.GetGetMethod(true) != null) accessors.Add("get");
            if (property.GetSetMethod(true) != null) accessors.Add("set");
            return string.Join("; ", accessors);
        }

        private static bool IsCompilerGenerated(MemberInfo member) =>
            member.Name.StartsWith("<", StringComparison.Ordinal) ||
            ((member is MethodBase method && method.IsSpecialName) || (member is PropertyInfo property && property.GetGetMethod() != null && property.GetSetMethod() != null && property.Name == "Item"));

        private static List<string> GetAttributeNames(Type type)
        {
            try
            {
                return type.GetCustomAttributesData()
                    .Where(a => a.AttributeType.Namespace?.StartsWith("System.", StringComparison.Ordinal) != true ||
                               a.AttributeType.Name is "ObsoleteAttribute" or "ThreadSafeAttribute")
                    .Select(a =>
                    {
                        var name = a.AttributeType.Name.Replace("Attribute", "");
                        if (a.ConstructorArguments.Count > 0 && a.ConstructorArguments[0].Value is string message)
                            return $"{name}(\"{message}\")";
                        return name;
                    })
                    .Distinct()
                    .Take(10)
                    .ToList();
            }
            catch (Exception)
            {
                return new List<string>();
            }
        }

        private static List<string> SafeEnumValues(Type type)
        {
            var results = new List<string>();
            try
            {
                foreach (var value in Enum.GetValues(type))
                {
                    string? name = null;
                    try { name = Enum.GetName(type, value); } catch { }
                    if (name != null)
                        results.Add($"{name} = {Convert.ToInt64(value)}");
                }
            }
            catch (Exception)
            {
                // Enum values are best-effort.
            }
            return results;
        }

        #endregion
    }
}
