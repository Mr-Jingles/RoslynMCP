using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoslynMcpServer.Models;
using System.Collections.Concurrent;
using System.Xml.Linq;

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
        public async Task<Solution> GetSolutionAsync(string solutionPath)
        {
            if (string.IsNullOrWhiteSpace(solutionPath))
                throw new ArgumentException("A solution path is required.", nameof(solutionPath));

            var fullPath = Path.GetFullPath(solutionPath);

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Solution file not found: {fullPath}", fullPath);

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
