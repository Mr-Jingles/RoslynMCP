using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Models;
using RoslynMcpServer.Services;
using System.ComponentModel;
using System.Text;

namespace RoslynMcpServer.Tools
{
    [McpServerToolType]
    public class CodeInspectionTools
    {
        [McpServerTool, Description("Get the actual source code of a symbol (method body, class, property...) with line numbers")]
        public static async Task<string> GetSymbolSource(
            [Description("Exact symbol name to get the source for")] string symbolName,
            [Description("Path to solution file (.sln)")] string solutionPath,
            IServiceProvider? serviceProvider = null)
        {
            try
            {
                var validator = serviceProvider?.GetService<SecurityValidator>();
                if (!validator?.ValidateSolutionPath(solutionPath) ?? false)
                    return "Error: Invalid solution path provided.";

                var searchService = serviceProvider?.GetService<SymbolSearchService>();
                if (searchService == null)
                    return "Error: Symbol search service not available.";

                var source = await searchService.GetSymbolSourceAsync(symbolName, solutionPath);
                if (source == null)
                    return $"No source found for symbol '{symbolName}'. It may be defined in a referenced assembly rather than this solution.";

                var output = new StringBuilder();
                output.AppendLine($"**{source.Name}** ({source.Kind}, {source.Accessibility})");
                output.AppendLine($"Full Name: `{source.FullName}`");
                output.AppendLine($"Location: {Path.GetFileName(source.FilePath)}:{source.StartLine}-{source.EndLine}");
                if (source.Truncated)
                    output.AppendLine("(truncated — symbol is longer than 300 lines)");
                output.AppendLine();
                output.AppendLine("```csharp");
                output.AppendLine(source.Source);
                output.AppendLine("```");

                return output.ToString();
            }
            catch (Exception ex)
            {
                var logger = serviceProvider?.GetService<ILogger<CodeInspectionTools>>();
                logger?.LogError(ex, "Error getting source for symbol: {SymbolName}", symbolName);
                return "Error: An unexpected error occurred while reading the symbol source.";
            }
        }

        [McpServerTool, Description("Find all classes implementing an interface, or members overriding/implementing a method/property")]
        public static async Task<string> FindImplementations(
            [Description("Name of the interface, abstract or virtual member to find implementations for")] string symbolName,
            [Description("Path to solution file (.sln)")] string solutionPath,
            IServiceProvider? serviceProvider = null)
        {
            try
            {
                var validator = serviceProvider?.GetService<SecurityValidator>();
                if (!validator?.ValidateSolutionPath(solutionPath) ?? false)
                    return "Error: Invalid solution path provided.";

                var searchService = serviceProvider?.GetService<SymbolSearchService>();
                if (searchService == null)
                    return "Error: Symbol search service not available.";

                var results = await searchService.FindImplementationsAsync(symbolName, solutionPath);
                if (results.Count == 0)
                    return $"No implementations found for '{symbolName}' in this solution. If it is an interface, implementing classes may live outside the solution.";

                var output = new StringBuilder();
                output.AppendLine($"Found {results.Count} implementation(s) of **{symbolName}**:\n");

                foreach (var group in results.GroupBy(r => r.ImplementingType).OrderBy(g => g.Key))
                {
                    output.AppendLine($"**{group.Key}** ({group.First().ProjectName}) — {group.First().Location}");
                    var members = group.Where(r => !string.IsNullOrEmpty(r.MemberName)).Select(r => r.MemberName);
                    if (members.Any())
                        output.AppendLine($"  Implements: {string.Join(", ", members.Distinct())}");
                    output.AppendLine();
                }

                return output.ToString();
            }
            catch (Exception ex)
            {
                var logger = serviceProvider?.GetService<ILogger<CodeInspectionTools>>();
                logger?.LogError(ex, "Error finding implementations of: {SymbolName}", symbolName);
                return "Error: An unexpected error occurred while finding implementations.";
            }
        }

        [McpServerTool, Description("Get the type hierarchy for a class/struct/interface: base types and all derived/implementing types in the solution")]
        public static async Task<string> GetHierarchy(
            [Description("Name of the type to get the hierarchy for")] string symbolName,
            [Description("Path to solution file (.sln)")] string solutionPath,
            IServiceProvider? serviceProvider = null)
        {
            try
            {
                var validator = serviceProvider?.GetService<SecurityValidator>();
                if (!validator?.ValidateSolutionPath(solutionPath) ?? false)
                    return "Error: Invalid solution path provided.";

                var searchService = serviceProvider?.GetService<SymbolSearchService>();
                if (searchService == null)
                    return "Error: Symbol search service not available.";

                var hierarchy = await searchService.GetHierarchyAsync(symbolName, solutionPath);
                if (hierarchy == null)
                    return $"No type named '{symbolName}' found in this solution.";

                var output = new StringBuilder();
                output.AppendLine($"**Type Hierarchy for {hierarchy.TypeName}**\n");

                output.AppendLine("Base types:");
                if (hierarchy.BaseTypes.Count == 0)
                    output.AppendLine("  • (none — root type)");
                foreach (var baseType in hierarchy.BaseTypes)
                    output.AppendLine($"  • {baseType}");
                output.AppendLine();

                output.AppendLine($"Derived / implementing types ({hierarchy.DerivedTypes.Count}):");
                if (hierarchy.DerivedTypes.Count == 0)
                    output.AppendLine("  • (none found in this solution)");
                foreach (var derived in hierarchy.DerivedTypes.Take(50))
                {
                    var member = string.IsNullOrEmpty(derived.MemberName) ? "" : $" — {derived.MemberName}";
                    output.AppendLine($"  • {derived.ImplementingType}{member} ({derived.ProjectName}, {derived.Location})");
                }
                if (hierarchy.DerivedTypes.Count > 50)
                    output.AppendLine($"    ... and {hierarchy.DerivedTypes.Count - 50} more");

                return output.ToString();
            }
            catch (Exception ex)
            {
                var logger = serviceProvider?.GetService<ILogger<CodeInspectionTools>>();
                logger?.LogError(ex, "Error getting hierarchy for: {SymbolName}", symbolName);
                return "Error: An unexpected error occurred while building the type hierarchy.";
            }
        }

        [McpServerTool, Description("Compile-check the solution (or one project) with Roslyn and report all errors and warnings")]
        public static async Task<string> CompileCheck(
            [Description("Path to solution file (.sln)")] string solutionPath,
            [Description("Optional: only check this project by name")] string? projectName = null,
            IServiceProvider? serviceProvider = null)
        {
            try
            {
                var validator = serviceProvider?.GetService<SecurityValidator>();
                if (!validator?.ValidateSolutionPath(solutionPath) ?? false)
                    return "Error: Invalid solution path provided.";

                var analysisService = serviceProvider?.GetService<CodeAnalysisService>();
                if (analysisService == null)
                    return "Error: Code analysis service not available.";

                var diagnostics = await analysisService.CompileCheckAsync(solutionPath, projectName);

                var errors = diagnostics.Count(d => d.Severity == "Error");
                var warnings = diagnostics.Count(d => d.Severity == "Warning");

                var output = new StringBuilder();
                if (diagnostics.Count == 0)
                {
                    output.AppendLine("✅ Compilation successful — no errors or warnings.");
                    return output.ToString();
                }

                output.AppendLine($"**Compile Check**: {errors} error(s), {warnings} warning(s)\n");

                var shown = diagnostics.Take(50);
                foreach (var d in shown)
                {
                    var location = string.IsNullOrEmpty(d.FilePath) || d.LineNumber == 0
                        ? "(no location)"
                        : $"{Path.GetFileName(d.FilePath)}:{d.LineNumber}";
                    output.AppendLine($"• [{d.Severity}] {d.Id}: {d.Message} — {location} ({d.ProjectName})");
                }

                if (diagnostics.Count > 50)
                    output.AppendLine($"\n... and {diagnostics.Count - 50} more diagnostic(s)");

                return output.ToString();
            }
            catch (Exception ex)
            {
                var logger = serviceProvider?.GetService<ILogger<CodeInspectionTools>>();
                logger?.LogError(ex, "Error running compile check");
                return "Error: An unexpected error occurred during the compile check.";
            }
        }

        [McpServerTool, Description("List all projects in a solution with their target frameworks and source files")]
        public static async Task<string> ListProjects(
            [Description("Path to solution file (.sln)")] string solutionPath,
            IServiceProvider? serviceProvider = null)
        {
            try
            {
                var validator = serviceProvider?.GetService<SecurityValidator>();
                if (!validator?.ValidateSolutionPath(solutionPath) ?? false)
                    return "Error: Invalid solution path provided.";

                var analysisService = serviceProvider?.GetService<CodeAnalysisService>();
                if (analysisService == null)
                    return "Error: Code analysis service not available.";

                var projects = await analysisService.ListProjectsAsync(solutionPath);

                var output = new StringBuilder();
                output.AppendLine($"**{projects.Count} project(s) in solution:**\n");

                foreach (var project in projects)
                {
                    output.AppendLine($"### {project.Name}");
                    if (project.TargetFrameworks.Any())
                        output.AppendLine($"  Target: {string.Join(", ", project.TargetFrameworks)}");
                    output.AppendLine($"  Path: `{project.Path}`");
                    output.AppendLine($"  Files ({project.FileCount}):");

                    var shown = project.Files.Take(30);
                    foreach (var file in shown)
                        output.AppendLine($"    • {file}");
                    if (project.Files.Count > 30)
                        output.AppendLine($"      ... and {project.Files.Count - 30} more files");

                    if (project.ProjectReferences.Any())
                        output.AppendLine($"  Project references: {string.Join(", ", project.ProjectReferences)}");
                    output.AppendLine();
                }

                return output.ToString();
            }
            catch (Exception ex)
            {
                var logger = serviceProvider?.GetService<ILogger<CodeInspectionTools>>();
                logger?.LogError(ex, "Error listing projects");
                return "Error: An unexpected error occurred while listing projects.";
            }
        }

        [McpServerTool, Description("Search the text of all C# source files with a regular expression (finds string literals, config keys, log messages...)]")]
        public static async Task<string> SearchCode(
            [Description("Regular expression to search for in file contents (line-based)")] string pattern,
            [Description("Path to solution file (.sln)")] string solutionPath,
            [Description("Whether the match is case-insensitive")] bool ignoreCase = true,
            [Description("Maximum number of matches to return")] int maxResults = 50,
            IServiceProvider? serviceProvider = null)
        {
            try
            {
                var validator = serviceProvider?.GetService<SecurityValidator>();
                if (!validator?.ValidateSolutionPath(solutionPath) ?? false)
                    return "Error: Invalid solution path provided.";

                var analysisService = serviceProvider?.GetService<CodeAnalysisService>();
                if (analysisService == null)
                    return "Error: Code analysis service not available.";

                var results = await analysisService.SearchCodeAsync(pattern, solutionPath, ignoreCase, maxResults);
                if (results.Count == 0)
                    return $"No matches found for /{pattern}/ in this solution.";

                var output = new StringBuilder();
                output.AppendLine($"Found {results.Count} match(es) for `/{pattern}/`:\n");

                foreach (var group in results.GroupBy(r => r.FilePath).OrderBy(g => g.Key))
                {
                    output.AppendLine($"**{group.First().ProjectName}: {Path.GetFileName(group.Key)}**");
                    foreach (var match in group.OrderBy(m => m.LineNumber))
                        output.AppendLine($"  L{match.LineNumber}: `{Truncate(match.LineText, 200)}`");
                    output.AppendLine();
                }

                return output.ToString();
            }
            catch (ArgumentException ex)
            {
                // Invalid regex — safe to surface the message so the caller can fix it.
                return $"Error: {ex.Message}";
            }
            catch (Exception ex)
            {
                var logger = serviceProvider?.GetService<ILogger<CodeInspectionTools>>();
                logger?.LogError(ex, "Error searching code with pattern: {Pattern}", pattern);
                return "Error: An unexpected error occurred while searching the code.";
            }
        }

        private static string Truncate(string value, int maxLength)
        {
            if (value.Length <= maxLength) return value;
            return value.Substring(0, maxLength) + "…";
        }
    }
}
