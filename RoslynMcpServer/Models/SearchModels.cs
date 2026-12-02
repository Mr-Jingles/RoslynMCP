using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Models
{
    public class SymbolSearchResult
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string Accessibility { get; set; } = string.Empty;
        public SymbolKind SymbolKind { get; set; }
        public string Namespace { get; set; } = string.Empty;
    }

    public class ReferenceResult
    {
        public string SymbolName { get; set; } = string.Empty;
        public string DocumentPath { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public int ColumnNumber { get; set; }
        public string LineText { get; set; } = string.Empty;
        public List<string> Context { get; set; } = new();
        public bool IsDefinition { get; set; }
        public string ReferenceKind { get; set; } = string.Empty;
    }

    public class SymbolInfo
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Accessibility { get; set; } = string.Empty;
        public string DeclaringType { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public string Assembly { get; set; } = string.Empty;
        public string Documentation { get; set; } = string.Empty;
        public List<string> Parameters { get; set; } = new();
        public string ReturnType { get; set; } = string.Empty;
        public List<string> Attributes { get; set; } = new();
        public string SourceLocation { get; set; } = string.Empty;
    }

    public class DependencyAnalysis
    {
        public string ProjectName { get; set; } = string.Empty;
        public List<ProjectDependency> Dependencies { get; set; } = new();
        public List<NamespaceUsage> NamespaceUsages { get; set; } = new();
        public int TotalSymbols { get; set; }
        public int PublicSymbols { get; set; }
        public int InternalSymbols { get; set; }
    }

    public class ProjectDependency
    {
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty; // ProjectReference, PackageReference, etc.
        public int UsageCount { get; set; }
    }

    public class NamespaceUsage
    {
        public string Namespace { get; set; } = string.Empty;
        public int UsageCount { get; set; }
        public List<string> UsedTypes { get; set; } = new();
    }

    public class ComplexityResult
    {
        public string MethodName { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public int Complexity { get; set; }
        public string ClassName { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
    }

    public class AnalysisResult
    {
        public int ProcessedDocuments { get; set; }
        public List<SymbolSearchResult> Symbols { get; set; } = new();
        public List<ComplexityResult> ComplexityIssues { get; set; } = new();
        public DateTime AnalysisStartTime { get; set; }
        public DateTime AnalysisEndTime { get; set; }
        public TimeSpan Duration => AnalysisEndTime - AnalysisStartTime;
    }

    /// <summary>The source code of a symbol, with line numbers.</summary>
    public class SymbolSourceResult
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Accessibility { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public int StartLine { get; set; }
        public int EndLine { get; set; }
        /// <summary>Source text with line numbers, e.g. "  12: public void Foo()".</summary>
        public string Source { get; set; } = string.Empty;
        public bool Truncated { get; set; }
    }

    /// <summary>A type or member that implements an interface / abstract member.</summary>
    public class ImplementationInfo
    {
        public string SymbolName { get; set; } = string.Empty;
        public string ImplementingType { get; set; } = string.Empty;
        public string MemberName { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
    }

    /// <summary>Base types and derived types for a class/struct/interface.</summary>
    public class TypeHierarchy
    {
        public string TypeName { get; set; } = string.Empty;
        public List<string> BaseTypes { get; set; } = new();
        public List<ImplementationInfo> DerivedTypes { get; set; } = new();
    }

    /// <summary>A project in a solution, with its target frameworks and files.</summary>
    public class ProjectInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public List<string> TargetFrameworks { get; set; } = new();
        public int FileCount { get; set; }
        public List<string> Files { get; set; } = new();
        public List<string> ProjectReferences { get; set; } = new();
    }

    /// <summary>A compiler diagnostic (error or warning) from a Roslyn compilation.</summary>
    public class CompileDiagnostic
    {
        public string Severity { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public int LineNumber { get; set; }
    }

    /// <summary>A regex match inside a source file.</summary>
    public class CodeMatchResult
    {
        public string FilePath { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public string LineText { get; set; } = string.Empty;
    }

    /// <summary>A rough decompilation of a .NET assembly via System.Reflection (signatures only, no method bodies).</summary>
    public class DecompiledAssembly
    {
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public int TypeCount { get; set; }
        /// <summary>True when the type list was cut off to keep the output manageable.</summary>
        public bool Truncated { get; set; }
        public List<DecompiledType> Types { get; set; } = new();
    }

    /// <summary>A type found inside a decompiled assembly.</summary>
    public class DecompiledType
    {
        public string FullName { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty; // class, struct, interface, enum, delegate
        public string Accessibility { get; set; } = string.Empty;
        public string BaseType { get; set; } = string.Empty;
        public List<string> Interfaces { get; set; } = new();
        public List<string> Attributes { get; set; } = new();
        /// <summary>Enum literal values, e.g. "None = 0". Empty for non-enum types.</summary>
        public List<string> EnumValues { get; set; } = new();
        public List<DecompiledMember> Members { get; set; } = new();
    }

    /// <summary>A member (method, property, field, event or constructor) of a decompiled type.</summary>
    public class DecompiledMember
    {
        public string Kind { get; set; } = string.Empty; // method, property, field, event, constructor
        public string Name { get; set; } = string.Empty;
        /// <summary>A C#-like signature, e.g. "int Add(int a, int b)" or "string Name { get; set; }".</summary>
        public string Signature { get; set; } = string.Empty;
        public string Accessibility { get; set; } = string.Empty;
    }
}