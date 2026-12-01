using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using RoslynMcpServer.Models;
using System.Text.RegularExpressions;
using MsSymbolInfo = Microsoft.CodeAnalysis.SymbolInfo;
using SymbolInfo = RoslynMcpServer.Models.SymbolInfo;

namespace RoslynMcpServer.Services
{
    public class SymbolSearchService
    {
        private readonly CodeAnalysisService _codeAnalysis;
        private readonly ILogger<SymbolSearchService> _logger;
        private readonly IMemoryCache _cache;

        public SymbolSearchService(CodeAnalysisService codeAnalysis, 
            ILogger<SymbolSearchService> logger, IMemoryCache cache)
        {
            _codeAnalysis = codeAnalysis;
            _logger = logger;
            _cache = cache;
        }

        public async Task<IEnumerable<SymbolSearchResult>> SearchSymbolsAsync(
            string pattern, string solutionPath, string symbolTypes, bool ignoreCase)
        {
            var solution = await _codeAnalysis.GetSolutionAsync(solutionPath);
            var typeFilter = ParseSymbolTypes(symbolTypes);
            var regex = CreateWildcardRegex(pattern, ignoreCase);
            
            var results = new List<SymbolSearchResult>();
            
            // Search across all projects in parallel
            var searchTasks = solution.Projects
                .Where(p => p.SupportsCompilation)
                .Select(project => SearchProjectSymbolsAsync(project, regex, typeFilter));
            
            var projectResults = await Task.WhenAll(searchTasks);
            
            foreach (var projectResult in projectResults)
                results.AddRange(projectResult);
            
            // Sort by relevance score
            return results
                .OrderByDescending(r => CalculateRelevanceScore(r, pattern))
                .ThenBy(r => r.Name);
        }

        private async Task<IEnumerable<SymbolSearchResult>> SearchProjectSymbolsAsync(
            Project project, Regex pattern, HashSet<SymbolKind> typeFilter)
        {
            var results = new List<SymbolSearchResult>();
            
            try
            {
                var compilation = await project.GetCompilationAsync();
                if (compilation == null) return results;
                
                var symbols = GetFilteredSymbols(compilation, typeFilter);
                
                foreach (var symbol in symbols)
                {
                    if (pattern.IsMatch(symbol.Name) || pattern.IsMatch(symbol.ToDisplayString()))
                    {
                        results.Add(CreateSearchResult(symbol, project));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error searching project: {ProjectName}", project.Name);
            }
            
            return results;
        }

        private static Regex CreateWildcardRegex(string pattern, bool ignoreCase)
        {
            // Convert wildcard pattern to regex.
            // Regex.Escape turns '*' into '\*' (a single backslash), so we must
            // replace the two-character sequence "\*" — not "\\*". Replacing the
            // wrong sequence left literal asterisks in the regex, which is why
            // patterns like "Form*" or "*" matched nothing.
            var regexPattern = Regex.Escape(pattern)
                .Replace("\\*", ".*")
                .Replace("\\?", ".");

            var options = RegexOptions.Compiled;
            if (ignoreCase) options |= RegexOptions.IgnoreCase;

            return new Regex($"^{regexPattern}$", options);
        }

        private HashSet<SymbolKind> ParseSymbolTypes(string symbolTypes)
        {
            var types = new HashSet<SymbolKind>();
            
            foreach (var type in symbolTypes.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                switch (type.Trim().ToLower())
                {
                    case "class": 
                    case "interface": 
                    case "struct": 
                    case "enum": 
                        types.Add(SymbolKind.NamedType); 
                        break;
                    case "method": types.Add(SymbolKind.Method); break;
                    case "property": types.Add(SymbolKind.Property); break;
                    case "field": types.Add(SymbolKind.Field); break;
                    case "event": types.Add(SymbolKind.Event); break;
                    case "namespace": types.Add(SymbolKind.Namespace); break;
                }
            }
            
            return types;
        }

        private IEnumerable<ISymbol> GetFilteredSymbols(Compilation compilation, HashSet<SymbolKind> typeFilter)
        {
            return GetAllSymbolsRecursive(compilation.GlobalNamespace)
                .Where(s => typeFilter.Contains(s.Kind));
        }

        private IEnumerable<ISymbol> GetAllSymbolsRecursive(INamespaceSymbol namespaceSymbol)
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

        private SymbolSearchResult CreateSearchResult(ISymbol symbol, Project project)
        {
            var location = symbol.Locations.FirstOrDefault();
            var lineNumber = location?.GetLineSpan().StartLinePosition.Line + 1 ?? 0;
            
            return new SymbolSearchResult
            {
                Name = symbol.Name,
                FullName = symbol.ToDisplayString(),
                Category = GetSymbolCategory(symbol),
                Location = $"{project.Name}:{Path.GetFileName(location?.SourceTree?.FilePath)}:{lineNumber}",
                ProjectName = project.Name,
                FilePath = location?.SourceTree?.FilePath ?? "",
                LineNumber = lineNumber,
                Summary = GetSymbolSummary(symbol),
                Accessibility = symbol.DeclaredAccessibility.ToString().ToLower(),
                SymbolKind = symbol.Kind,
                Namespace = symbol.ContainingNamespace?.ToDisplayString() ?? ""
            };
        }

        private string GetSymbolCategory(ISymbol symbol)
        {
            return symbol switch
            {
                INamedTypeSymbol namedType => namedType.TypeKind.ToString(),
                IMethodSymbol => "Method",
                IPropertySymbol => "Property",
                IFieldSymbol => "Field",
                IEventSymbol => "Event",
                INamespaceSymbol => "Namespace",
                _ => symbol.Kind.ToString()
            };
        }

        private string GetSymbolSummary(ISymbol symbol)
        {
            return symbol switch
            {
                IMethodSymbol method => $"({string.Join(", ", method.Parameters.Select(p => $"{p.Type.Name} {p.Name}"))})",
                IPropertySymbol property => $": {property.Type.Name}",
                IFieldSymbol field => $": {field.Type.Name}",
                INamedTypeSymbol type => $"{type.TypeKind} with {type.GetMembers().Length} members",
                _ => ""
            };
        }

        private double CalculateRelevanceScore(SymbolSearchResult result, string searchPattern)
        {
            double score = 0;
            
            // Exact match gets highest score
            if (result.Name.Equals(searchPattern.Replace("*", "").Replace("?", ""), 
                StringComparison.OrdinalIgnoreCase))
                score += 100;
            
            // Prefix match
            if (result.Name.StartsWith(searchPattern.Replace("*", ""), 
                StringComparison.OrdinalIgnoreCase))
                score += 50;
            
            // Length penalty (shorter names are more relevant)
            score -= result.Name.Length * 0.1;
            
            // Public accessibility bonus
            if (result.Accessibility == "public")
                score += 10;
            
            return score;
        }

        public async Task<IEnumerable<ReferenceResult>> FindReferencesAsync(
            string symbolName, string solutionPath, bool includeDefinition)
        {
            var solution = await _codeAnalysis.GetSolutionAsync(solutionPath);
            var targetSymbols = await FindSymbolsByNameAsync(solution, symbolName);
            
            var allReferences = new List<ReferenceResult>();
            
            foreach (var symbol in targetSymbols)
            {
                var references = await SymbolFinder.FindReferencesAsync(symbol, solution);
                
                foreach (var referencedSymbol in references)
                {
                    foreach (var location in referencedSymbol.Locations)
                    {
                        // Check if this location is a definition by comparing with the symbol's definition locations
                        var isDefinition = referencedSymbol.Definition.Locations.Any(defLoc => 
                            defLoc.SourceTree == location.Location.SourceTree && 
                            defLoc.SourceSpan == location.Location.SourceSpan);
                        
                        if (!includeDefinition && isDefinition)
                            continue;
                        
                        var reference = await CreateReferenceResultAsync(location, symbol, isDefinition);
                        if (reference != null)
                            allReferences.Add(reference);
                    }
                }
            }
            
            return allReferences
                .GroupBy(r => $"{r.DocumentPath}:{r.LineNumber}")
                .Select(g => g.First()) // Remove duplicates
                .OrderBy(r => r.DocumentPath)
                .ThenBy(r => r.LineNumber);
        }

        public async Task<IEnumerable<ISymbol>> FindSymbolsByNameAsync(Solution solution, string symbolName)
        {
            var symbols = new List<ISymbol>();

            foreach (var project in solution.Projects.Where(p => p.SupportsCompilation))
            {
                var compilation = await project.GetCompilationAsync();
                if (compilation != null)
                {
                    var projectSymbols = GetAllSymbolsRecursive(compilation.GlobalNamespace)
                        .Where(s => s.Name.Equals(symbolName, StringComparison.OrdinalIgnoreCase));
                    symbols.AddRange(projectSymbols);
                }
            }

            return symbols;
        }

        private async Task<ReferenceResult?> CreateReferenceResultAsync(
            ReferenceLocation location, ISymbol symbol, bool isDefinition)
        {
            if (location.Document == null) return null;
            
            var document = location.Document;
            var sourceText = await document.GetTextAsync();
            var lineSpan = location.Location.GetLineSpan();
            
            // Get surrounding context
            var lineNumber = lineSpan.StartLinePosition.Line;
            var line = sourceText.Lines[lineNumber];
            var contextStart = Math.Max(0, lineNumber - 2);
            var contextEnd = Math.Min(sourceText.Lines.Count - 1, lineNumber + 2);
            
            var context = sourceText.Lines
                .Skip(contextStart)
                .Take(contextEnd - contextStart + 1)
                .Select((l, i) => $"{contextStart + i + 1,4}: {l}")
                .ToList();
            
            return new ReferenceResult
            {
                SymbolName = symbol.Name,
                DocumentPath = document.FilePath ?? "",
                ProjectName = document.Project.Name,
                LineNumber = lineNumber + 1,
                ColumnNumber = lineSpan.StartLinePosition.Character + 1,
                LineText = line.ToString(),
                Context = context,
                IsDefinition = isDefinition,
                ReferenceKind = DetermineReferenceKind(location.Location, symbol)
            };
        }

        private string DetermineReferenceKind(Location location, ISymbol symbol)
        {
            // This is a simplified implementation
            // A more sophisticated version would analyze the syntax context
            return symbol.Kind switch
            {
                SymbolKind.Method => "Method Call",
                SymbolKind.Property => "Property Access",
                SymbolKind.Field => "Field Access",
                SymbolKind.NamedType => "Type Reference",
                _ => "Reference"
            };
        }

        public async Task<SymbolInfo?> GetSymbolInfoAsync(string symbolName, string solutionPath)
        {
            var solution = await _codeAnalysis.GetSolutionAsync(solutionPath);
            var symbols = await FindSymbolsByNameAsync(solution, symbolName);
            var symbol = symbols.FirstOrDefault();
            
            if (symbol == null) return null;
            
            var info = new SymbolInfo
            {
                Name = symbol.Name,
                FullName = symbol.ToDisplayString(),
                Kind = symbol.Kind.ToString(),
                Accessibility = symbol.DeclaredAccessibility.ToString(),
                DeclaringType = symbol.ContainingType?.Name ?? "",
                Namespace = symbol.ContainingNamespace?.ToDisplayString() ?? "",
                Assembly = symbol.ContainingAssembly?.Name ?? "",
                Documentation = symbol.GetDocumentationCommentXml() ?? ""
            };
            
            // Add method-specific information
            if (symbol is IMethodSymbol method)
            {
                info.Parameters = method.Parameters.Select(p => $"{p.Type.Name} {p.Name}").ToList();
                info.ReturnType = method.ReturnType.Name;
            }
            
            // Add property-specific information
            if (symbol is IPropertySymbol property)
            {
                info.ReturnType = property.Type.Name;
            }
            
            // Add attributes
            info.Attributes = symbol.GetAttributes()
                .Select(attr => attr.AttributeClass?.Name ?? "")
                .Where(name => !string.IsNullOrEmpty(name))
                .ToList();
            
            // Add source location
            var location = symbol.Locations.FirstOrDefault();
            if (location != null && location.SourceTree != null)
            {
                var lineSpan = location.GetLineSpan();
                info.SourceLocation = $"{Path.GetFileName(location.SourceTree.FilePath)}:{lineSpan.StartLinePosition.Line + 1}";
            }

            return info;
        }

        /// <summary>
        /// Returns the actual source code of a symbol (method body, class declaration, ...)
        /// with line numbers.
        /// </summary>
        public async Task<SymbolSourceResult?> GetSymbolSourceAsync(
            string symbolName, string solutionPath, int maxLines = 300)
        {
            var solution = await _codeAnalysis.GetSolutionAsync(solutionPath);
            var symbols = (await FindSymbolsByNameAsync(solution, symbolName)).ToList();

            // Prefer a symbol that has real source over metadata-only ones.
            var symbol = symbols.FirstOrDefault(s => s.Locations.Any(l => l.SourceTree != null))
                         ?? symbols.FirstOrDefault();
            if (symbol == null) return null;

            var location = symbol.Locations.FirstOrDefault(l => l.SourceTree != null);
            if (location?.SourceTree == null) return null; // metadata-only symbol (e.g. from a NuGet package)

            var sourceText = location.SourceTree.GetText();
            SyntaxNode? node = null;
            try
            {
                var root = location.SourceTree.GetRoot();
                if (root != null)
                    node = FindDeclarationNode(root.FindNode(location.SourceSpan), symbol.Kind);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not map symbol '{SymbolName}' to a syntax node", symbol.Name);
            }

            var span = node?.FullSpan ?? location.SourceSpan;

            var startLineNum = sourceText.Lines.GetLineFromPosition(span.Start).LineNumber;
            var endLineNum = sourceText.Lines.IndexOf(Math.Min(span.End, sourceText.Length - 1));

            var lines = new List<string>();
            for (var i = startLineNum; i <= endLineNum && lines.Count < maxLines; i++)
                lines.Add($"{i + 1,5}: {sourceText.Lines[i].ToString().TrimEnd()}");

            return new SymbolSourceResult
            {
                Name = symbol.Name,
                FullName = symbol.ToDisplayString(),
                Kind = GetSymbolCategory(symbol),
                Accessibility = symbol.DeclaredAccessibility.ToString(),
                FilePath = location.SourceTree.FilePath ?? "",
                StartLine = startLineNum + 1,
                EndLine = endLineNum + 1,
                Source = string.Join(Environment.NewLine, lines),
                Truncated = endLineNum - startLineNum + 1 > maxLines
            };
        }

        /// <summary>
        /// Finds all implementations of an interface (or abstract/virtual member) in the solution.
        /// </summary>
        public async Task<List<ImplementationInfo>> FindImplementationsAsync(
            string symbolName, string solutionPath)
        {
            var solution = await _codeAnalysis.GetSolutionAsync(solutionPath);
            var symbols = (await FindSymbolsByNameAsync(solution, symbolName)).ToList();

            // Prefer interfaces and methods/properties when the name is ambiguous.
            var target = symbols.FirstOrDefault(s => s is INamedTypeSymbol t && IsInterface(t))
                         ?? symbols.FirstOrDefault(s => s is IMethodSymbol or IPropertySymbol)
                         ?? symbols.FirstOrDefault();
            if (target == null) return new List<ImplementationInfo>();

            var results = new List<ImplementationInfo>();

            try
            {
                if (target is INamedTypeSymbol interfaceType && IsInterface(interfaceType))
                {
                    foreach (var impl in await SymbolFinder.FindImplementationsAsync(interfaceType, solution))
                        AddImplementation(results, impl, solution);
                }
                else if (target is IMethodSymbol or IPropertySymbol)
                {
                    foreach (var impl in await SymbolFinder.FindImplementationsAsync(target, solution))
                        AddImplementation(results, impl, solution);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error finding implementations of '{SymbolName}'", symbolName);
            }

            return results
                .OrderBy(r => r.ImplementingType)
                .ThenBy(r => r.MemberName)
                .ToList();
        }

        /// <summary>
        /// Returns base types and derived types for a class, struct or interface.
        /// </summary>
        public async Task<TypeHierarchy?> GetHierarchyAsync(string symbolName, string solutionPath)
        {
            var solution = await _codeAnalysis.GetSolutionAsync(solutionPath);
            var symbols = (await FindSymbolsByNameAsync(solution, symbolName)).ToList();

            var type = symbols.OfType<INamedTypeSymbol>().FirstOrDefault(t => t.IsDefinition)
                       ?? symbols.OfType<INamedTypeSymbol>().FirstOrDefault();
            if (type == null) return null;

            var hierarchy = new TypeHierarchy { TypeName = type.ToDisplayString() };

            // Base types: walk the full inheritance chain, not just direct bases.
            for (var baseType = type.BaseType; baseType != null && baseType.SpecialType != SpecialType.System_Object;
                 baseType = baseType.BaseType)
            {
                hierarchy.BaseTypes.Add(baseType.ToDisplayString());
            }

            // Interfaces implemented directly by this type.
            foreach (var iface in type.AllInterfaces.Distinct(SymbolEqualityComparer.Default).Where(i => i != null))
                hierarchy.BaseTypes.Add($"{iface!.ToDisplayString()} (interface)");

            // Derived types anywhere in the solution.
            try
            {
                foreach (var d in await SymbolFinder.FindDerivedClassesAsync(type, solution))
                    AddImplementation(hierarchy.DerivedTypes, d, solution);

                foreach (var i in await SymbolFinder.FindDerivedInterfacesAsync(type, solution))
                    AddImplementation(hierarchy.DerivedTypes, i, solution);

                // For interfaces, "derived" should also include implementing classes.
                if (IsInterface(type))
                {
                    var implementations = await SymbolFinder.FindImplementationsAsync(type, solution);
                    foreach (var impl in implementations)
                        AddImplementation(hierarchy.DerivedTypes, impl, solution);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error finding derived types of '{SymbolName}'", symbolName);
            }

            hierarchy.DerivedTypes = hierarchy.DerivedTypes
                .DistinctBy(r => $"{r.ImplementingType}|{r.MemberName}")
                .OrderBy(r => r.ImplementingType)
                .ToList();
            return hierarchy;
        }

        private static void AddImplementation(List<ImplementationInfo> results, ISymbol symbol, Solution solution)
        {
            var location = symbol.Locations.FirstOrDefault(l => l.SourceTree != null);
            if (location?.SourceTree == null) return; // skip metadata-only implementations

            results.Add(new ImplementationInfo
            {
                SymbolName = symbol.Name,
                ImplementingType = symbol.ContainingType?.ToDisplayString() ?? symbol.ToDisplayString(),
                MemberName = symbol is IMethodSymbol or IPropertySymbol ? symbol.Name : "",
                Location = $"{Path.GetFileName(location.SourceTree.FilePath)}:{location.GetLineSpan().StartLinePosition.Line + 1}",
                ProjectName = GetProjectName(solution, location.SourceTree)
            });
        }

        /// <summary>
        /// Determines whether a named type is an interface. This Roslyn build has no
        /// INamedTypeSymbol.IsInterface or TypeKind, so we rely on the standard Roslyn
        /// invariant that AllInterfaces includes the interface itself.
        /// </summary>
        private static bool IsInterface(INamedTypeSymbol type) => type.AllInterfaces.Contains(type, SymbolEqualityComparer.Default);

        /// <summary>
        /// Finds the project containing a syntax tree by matching document file paths,
        /// since this Roslyn build's SyntaxTree exposes no ProjectId.
        /// </summary>
        private static string GetProjectName(Solution solution, SyntaxTree tree)
        {
            if (string.IsNullOrEmpty(tree.FilePath)) return "";
            foreach (var proj in solution.Projects)
            {
                if (proj.Documents.Any(d => d.FilePath == tree.FilePath))
                    return proj.Name;
            }
            return "";
        }

        /// <summary>
        /// Walks up from a node found at the symbol's identifier to the declaration
        /// that matches the symbol kind (method, property, field, type...).
        /// </summary>
        private static SyntaxNode? FindDeclarationNode(SyntaxNode? start, SymbolKind kind)
        {
            if (start == null) return null;

            for (var node = start; node != null; node = node.Parent)
            {
                // Note: constructors report Kind == Method in Roslyn (IMethodSymbol.IsConstructor).
                switch (kind)
                {
                    case SymbolKind.Method:
                        if (node is MethodDeclarationSyntax) return node;
                        break;
                    case SymbolKind.Property:
                        if (node is PropertyDeclarationSyntax) return node;
                        break;
                    case SymbolKind.Field:
                        if (node is FieldDeclarationSyntax) return node;
                        break;
                    case SymbolKind.Event:
                        if (node is EventDeclarationSyntax) return node;
                        break;
                    case SymbolKind.NamedType:
                        if (node is ClassDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax or RecordDeclarationSyntax)
                            return node;
                        break;
                }
            }

            return start; // fall back to whatever FindNode gave us
        }
    }
}