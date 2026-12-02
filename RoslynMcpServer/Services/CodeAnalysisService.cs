using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoslynMcpServer.Models;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Xml.Linq;
// Disambiguate from Microsoft.CodeAnalysis.ProjectInfo (Workspaces package).
using ProjectInfo = RoslynMcpServer.Models.ProjectInfo;

namespace RoslynMcpServer.Services
{
    /// <summary>
    /// Loads solutions/projects with Roslyn (via MSBuild) and provides the
    /// shared analysis operations used by the MCP tools.
    /// </summary>
    public class CodeAnalysisService
    {
        private readonly ILogger<CodeAnalysisService> _logger;

        // The workspace must stay alive for the lifetime of this service:
        // disposing it would invalidate every Solution handed out to callers.
        private MSBuildWorkspace? _workspace;
        private readonly object _workspaceLock = new();

        // Loaded solutions are cached per path and refreshed when the .sln file changes.
        private readonly ConcurrentDictionary<string, CachedSolution> _solutionCache = new();
        private readonly SemaphoreSlim _loadSemaphore = new(1, 1);

        public CodeAnalysisService(ILogger<CodeAnalysisService> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Opens (or reuses a cached) Roslyn Solution for the given .sln file.
        /// </summary>
        /// <param name="solutionPath">The path to the solution file.</param>
        /// <param name="unloadCache">If true, bypasses the cache and loads a fresh solution from disk.</param>
        public async Task<Solution> GetSolutionAsync(string solutionPath, bool unloadCache = false)
        {
            if (string.IsNullOrWhiteSpace(solutionPath))
                throw new ArgumentException("A solution path is required.", nameof(solutionPath));

            var fullPath = Path.GetFullPath(solutionPath);

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Solution file not found: {fullPath}", fullPath);

            // If unloadCache is true, we ensure the cache is cleared for this path before proceeding.
            if (unloadCache)
            {
                _logger.LogInformation("Unloading cache for {SolutionPath} as requested.", fullPath);
                _solutionCache.TryRemove(fullPath, out _);
            }

            // Fast path: return the cached solution if it is still fresh.
            if (_solutionCache.TryGetValue(fullPath, out var cached) && IsFresh(cached, fullPath))
            {
                _logger.LogDebug("Using cached solution for {SolutionPath}", fullPath);
                return cached.Solution;
            }

            // Serialize loads so we never open the same solution twice concurrently.
            await _loadSemaphore.WaitAsync();
            try
            {
                // Re-check under the lock in case another call loaded it first.
                if (_solutionCache.TryGetValue(fullPath, out var cachedAgain) && IsFresh(cachedAgain, fullPath))
                    return cachedAgain.Solution;

                var workspace = GetWorkspace();
                _logger.LogInformation("Loading solution: {SolutionPath}", fullPath);

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var solution = await workspace.OpenSolutionAsync(fullPath);
                stopwatch.Stop();

                LogWorkspaceDiagnostics(workspace, fullPath);

                if (solution.Projects.Count() == 0)
                    throw new InvalidOperationException(
                        $"The solution at {fullPath} does not contain any projects.");

                _logger.LogInformation(
                    "Loaded solution '{SolutionFile}' with {ProjectCount} project(s) in {ElapsedMs}ms",
                    Path.GetFileName(fullPath), solution.Projects.Count(), stopwatch.ElapsedMilliseconds);

                var entry = new CachedSolution(solution, File.GetLastWriteTimeUtc(fullPath));
                _solutionCache[fullPath] = entry;
                return solution;
            }
            finally
            {
                _loadSemaphore.Release();
            }
        }

        /// <summary>
        /// Analyzes the dependencies (project + package references) and symbol/namespace
        /// usage patterns of the first compilable project in the solution.
        /// </summary>
        public async Task<DependencyAnalysis> AnalyzeDependenciesAsync(string solutionPath, int maxDepth = 3)
        {
            var solution = await GetSolutionAsync(solutionPath);

            var project = solution.Projects.FirstOrDefault(p => p.SupportsCompilation)
                ?? solution.Projects.FirstOrDefault();

            if (project == null)
                throw new InvalidOperationException("The solution does not contain any analyzable projects.");

            maxDepth = Math.Max(1, maxDepth);

            _logger.LogInformation(
                "Analyzing dependencies for project '{ProjectName}' (max depth: {MaxDepth})",
                project.Name, maxDepth);

            var analysis = new DependencyAnalysis
            {
                ProjectName = project.Name,
                Dependencies = CollectDependencies(solution, project, maxDepth),
                NamespaceUsages = await CollectNamespaceUsagesAsync(project)
            };

            // Count symbols and their accessibility across the whole compilation.
            var compilation = await project.GetCompilationAsync();
            if (compilation != null)
            {
                foreach (var symbol in GetAllSymbolsRecursive(compilation.GlobalNamespace))
                {
                    analysis.TotalSymbols++;
                    switch (symbol.DeclaredAccessibility)
                    {
                        case Accessibility.Public:
                            analysis.PublicSymbols++;
                            break;
                        case Accessibility.Internal:
                            analysis.InternalSymbols++;
                            break;
                    }
                }
            }

            _logger.LogInformation(
                "Dependency analysis complete for '{ProjectName}': {TotalSymbols} symbols, {Dependencies} dependencies",
                project.Name, analysis.TotalSymbols, analysis.Dependencies.Count);

            return analysis;
        }

        /// <summary>
        /// Lists all projects in the solution with target frameworks and source files.
        /// </summary>
        public async Task<List<ProjectInfo>> ListProjectsAsync(string solutionPath)
        {
            var solution = await GetSolutionAsync(solutionPath);

            return solution.Projects.Select(project => new ProjectInfo
            {
                Name = project.Name,
                Path = project.FilePath ?? "",
                TargetFrameworks = GetTargetFrameworks(project),
                FileCount = project.Documents.Count(d => d.FilePath != null),
                Files = project.Documents
                    .Where(d => d.FilePath != null)
                    .Select(d => MakeRelative(project, d))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                ProjectReferences = project.ProjectReferences
                    .Select(r => solution.GetProject(r.ProjectId)?.Name ?? "")
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct()
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            })
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        }

        /// <summary>
        /// Reads the target framework(s) from the .csproj file. Roslyn's Project API does not
        /// expose a TargetFramework property, so we parse the MSBuild XML directly (matching by
        /// local element name to stay independent of any MSBuild namespace prefix).
        /// </summary>
        private List<string> GetTargetFrameworks(Project project)
        {
            var result = new List<string>();
            try
            {
                if (!string.IsNullOrEmpty(project.FilePath) && File.Exists(project.FilePath))
                {
                    var doc = XDocument.Load(project.FilePath);
                    foreach (var element in doc.Descendants()
                                 .Where(e => e.Name.LocalName == "TargetFramework" || e.Name.LocalName == "TargetFrameworks"))
                    {
                        var value = (element.Value ?? "").Trim();
                        if (!string.IsNullOrEmpty(value))
                            result.AddRange(value.Split(';', StringSplitOptions.RemoveEmptyEntries));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read target frameworks from '{ProjectPath}'", project.FilePath);
            }

            return result.Distinct().ToList();
        }

        private static string MakeRelative(Project project, Document document)
        {
            var projDir = Path.GetDirectoryName(project.FilePath);
            if (string.IsNullOrEmpty(projDir)) return Path.GetFileName(document.FilePath ?? "");
            try
            {
                return System.IO.Path.GetRelativePath(projDir, document.FilePath!).Replace('\\', '/');
            }
            catch
            {
                return document.Name;
            }
        }

        /// <summary>
        /// Runs a Roslyn compilation over the solution (or one project) and returns
        /// all compiler errors and warnings. No external build is required.
        /// </summary>
        public async Task<List<CompileDiagnostic>> CompileCheckAsync(
            string solutionPath, string? projectName = null)
        {
            var solution = await GetSolutionAsync(solutionPath, true);

            var projects = solution.Projects.Where(p => p.SupportsCompilation).ToList();
            if (!string.IsNullOrWhiteSpace(projectName))
                projects = projects.Where(p => p.Name.Equals(projectName, StringComparison.OrdinalIgnoreCase)).ToList();

            if (projects.Count == 0)
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(projectName)
                        ? "The solution does not contain any compilable projects."
                        : $"Project '{projectName}' was not found in the solution.");

            _logger.LogInformation("Running compile check on {Count} project(s)", projects.Count);

            var diagnostics = new List<CompileDiagnostic>();
            foreach (var project in projects)
            {
                try
                {
                    var compilation = await project.GetCompilationAsync();
                    if (compilation == null) continue;

                    foreach (var diagnostic in compilation.GetDiagnostics()
                                 .Where(d => d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error))
                    {
                        diagnostics.Add(new CompileDiagnostic
                        {
                            Severity = diagnostic.Severity.ToString(),
                            Id = diagnostic.Id,
                            Message = diagnostic.GetMessage(),
                            ProjectName = project.Name,
                            FilePath = diagnostic.Location.SourceTree?.FilePath ?? "",
                            LineNumber = diagnostic.Location.IsInSource
                                ? diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1
                                : 0
                        });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Compile check failed for project '{ProjectName}'", project.Name);
                }
            }

            diagnostics = diagnostics
                .OrderBy(d => d.Severity == "Error" ? 0 : 1)
                .ThenBy(d => d.FilePath)
                .ThenBy(d => d.LineNumber)
                .ToList();

            _logger.LogInformation(
                "Compile check complete: {Errors} error(s), {Warnings} warning(s)",
                diagnostics.Count(d => d.Severity == "Error"),
                diagnostics.Count(d => d.Severity == "Warning"));

            return diagnostics;
        }

        /// <summary>
        /// Searches the text of all C# source files with a regular expression
        /// (line-based, ripgrep-style). Finds string literals, config keys and
        /// anything else symbol search cannot see.
        /// </summary>
        public async Task<List<CodeMatchResult>> SearchCodeAsync(
            string pattern, string solutionPath, bool ignoreCase = true, int maxResults = 100)
        {
            Regex regex;
            try
            {
                var options = RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : 0);
                regex = new Regex(pattern, options);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Invalid regular expression: {ex.Message}", nameof(pattern), ex);
            }

            var solution = await GetSolutionAsync(solutionPath);
            maxResults = Math.Max(1, maxResults);

            var results = new List<CodeMatchResult>();
            foreach (var project in solution.Projects.Where(p => p.SupportsCompilation))
            {
                foreach (var document in project.Documents.Where(d => d.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
                {
                    if (results.Count >= maxResults) break;

                    try
                    {
                        var text = await document.GetTextAsync();
                        for (var i = 0; i < text.Lines.Count && results.Count < maxResults; i++)
                        {
                            if (!regex.IsMatch(text.Lines[i].ToString())) continue;

                            results.Add(new CodeMatchResult
                            {
                                FilePath = document.FilePath ?? "",
                                ProjectName = project.Name,
                                LineNumber = i + 1,
                                LineText = text.Lines[i].ToString().Trim()
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not search document '{Document}'", document.Name);
                    }
                }
            }

            return results;
        }

        /// <summary>
        /// Drops any cached solutions (e.g. after the user edits their solution).
        /// </summary>
        public void InvalidateCache(string? solutionPath = null)
        {
            if (solutionPath == null)
            {
                _solutionCache.Clear();
                return;
            }

            var fullPath = Path.GetFullPath(solutionPath);
            _solutionCache.TryRemove(fullPath, out _);
        }

        #region Helpers

        private MSBuildWorkspace GetWorkspace()
        {
            if (_workspace == null)
            {
                lock (_workspaceLock)
                {
                    _workspace ??= MSBuildWorkspace.Create();
                }
            }
            return _workspace;
        }

        private static bool IsFresh(CachedSolution cached, string fullPath)
        {
            try
            {
                return File.GetLastWriteTimeUtc(fullPath) == cached.LastWriteTimeUtc;
            }
            catch
            {
                return false; // If we can't stat the file, reload to be safe.
            }
        }

        private void LogWorkspaceDiagnostics(MSBuildWorkspace workspace, string solutionPath)
        {
            foreach (var diagnostic in workspace.Diagnostics)
            {
                _logger.LogWarning("MSBuild issue while loading {SolutionPath}: {Message}", solutionPath, diagnostic.Message);
            }
        }

        private List<ProjectDependency> CollectDependencies(
            Solution solution, Project project, int maxDepth)
        {
            var dependencies = new List<ProjectDependency>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Walk the transitive project-reference graph up to maxDepth.
            var queue = new Queue<(Project Current, int Depth)>();
            queue.Enqueue((project, 1));
            var visited = new HashSet<ProjectId> { project.Id };

            while (queue.Count > 0)
            {
                var (current, depth) = queue.Dequeue();

                foreach (var reference in current.ProjectReferences)
                {
                    var referencedProject = solution.GetProject(reference.ProjectId);
                    if (referencedProject == null) continue;

                    AddDependency(dependencies, seen, new ProjectDependency
                    {
                        Name = referencedProject.Name,
                        Type = "ProjectReference",
                        UsageCount = 1
                    });

                    if (depth < maxDepth && visited.Add(referencedProject.Id))
                        queue.Enqueue((referencedProject, depth + 1));
                }
            }

            // Package references are read from the project file itself.
            CollectPackageReferences(project, dependencies, seen);

            return dependencies;
        }

        private void CollectPackageReferences(
            Project project, List<ProjectDependency> dependencies, HashSet<string> seen)
        {
            try
            {
                var csProjPath = project.FilePath;
                if (string.IsNullOrEmpty(csProjPath) || !File.Exists(csProjPath))
                    return;

                // Match on local name so this works with or without an MSBuild XML namespace.
                var doc = XDocument.Load(csProjPath);
                foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
                {
                    var name = item.Attribute("Include")?.Value;
                    if (string.IsNullOrEmpty(name)) continue;

                    AddDependency(dependencies, seen, new ProjectDependency
                    {
                        Name = name,
                        Version = item.Attribute("Version")?.Value ?? "",
                        Type = "PackageReference",
                        UsageCount = 1
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read package references for '{ProjectName}'", project.Name);
            }
        }

        private static void AddDependency(
            List<ProjectDependency> dependencies, HashSet<string> seen, ProjectDependency dependency)
        {
            if (seen.Add(dependency.Name))
                dependencies.Add(dependency);
            else
            {
                var existing = dependencies.First(d => string.Equals(d.Name, dependency.Name, StringComparison.OrdinalIgnoreCase));
                existing.UsageCount++;
            }
        }

        private async Task<List<NamespaceUsage>> CollectNamespaceUsagesAsync(Project project)
        {
            var usages = new Dictionary<string, NamespaceUsage>(StringComparer.Ordinal);

            // Count using directives across all C# documents in the project.
            foreach (var document in project.Documents.Where(d => d.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var root = await document.GetSyntaxRootAsync();
                    if (root == null) continue;

                    foreach (var usingDirective in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                    {
                        var name = usingDirective.Name?.ToString();
                        if (string.IsNullOrEmpty(name)) continue;

                        if (!usages.TryGetValue(name, out var usage))
                        {
                            usage = new NamespaceUsage { Namespace = name };
                            usages[name] = usage;
                        }
                        usage.UsageCount++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not analyze using directives in '{Document}'", document.Name);
                }
            }

            // Record the top-level types declared in each namespace.
            var compilation = await project.GetCompilationAsync();
            if (compilation != null)
            {
                foreach (var symbol in GetAllSymbolsRecursive(compilation.GlobalNamespace))
                {
                    if (symbol is not INamedTypeSymbol namedType || namedType.ContainingType != null)
                        continue;

                    var ns = namedType.ContainingNamespace.ToDisplayString();
                    if (ns.Length == 0) continue; // Skip the global namespace.

                    if (!usages.TryGetValue(ns, out var usage))
                    {
                        usage = new NamespaceUsage { Namespace = ns };
                        usages[ns] = usage;
                    }

                    if (usage.UsedTypes.Count < 10 && !usage.UsedTypes.Contains(namedType.Name))
                        usage.UsedTypes.Add(namedType.Name);
                }
            }

            return usages.Values.ToList();
        }

        private static IEnumerable<ISymbol> GetAllSymbolsRecursive(INamespaceSymbol namespaceSymbol)
        {
            foreach (var member in namespaceSymbol.GetMembers())
            {
                yield return member;

                switch (member)
                {
                    case INamespaceSymbol nestedNamespace:
                        foreach (var nested in GetAllSymbolsRecursive(nestedNamespace))
                            yield return nested;
                        break;

                    case INamedTypeSymbol namedType:
                        foreach (var typeMember in namedType.GetMembers())
                            yield return typeMember;
                        break;
                }
            }
        }

        private sealed class CachedSolution
        {
            public Solution Solution { get; }
            public DateTime LastWriteTimeUtc { get; }

            public CachedSolution(Solution solution, DateTime lastWriteTimeUtc)
            {
                Solution = solution;
                LastWriteTimeUtc = lastWriteTimeUtc;
            }
        }

        #endregion
    }
}
