# Roslyn MCP Server

A Model Context Protocol (MCP) server built with C# and Microsoft's Roslyn compiler platform. It provides intelligent code analysis, navigation, and exploration capabilities for any C# solution — fully compatible with **Claude Desktop**, Cursor, VS Code, or any other MCP-compatible client.

> ℹ️ This is a fork by Edward Collins, based on the original concept by Christopher Arquiza. The project continues active development with new features including assembly decompilation, multi-level caching (Memory + optional Redis), and enhanced tooling.

---

## Features

- **Wildcard Symbol Search** — Find classes, methods, properties using pattern matching (`*Service`, `Get*User`, etc.)
- **Reference Tracking** — Locate all usages of symbols across entire solutions
- **Symbol Information** — Get detailed metadata about types, methods, and members
- **Dependency Analysis** — Analyze project dependencies and namespace usage patterns
- **Code Complexity Analysis** — Identify high-complexity methods using cyclomatic complexity metrics
- **Assembly Decompilation** — Rough-decompile .NET assemblies to inspect compiled code without source files
- **Performance Optimized** — Multi-level caching (in-memory + optional Redis) with incremental analysis for large codebases
- **Secure by Design** — Path validation, input sanitization, and safe error handling

---

## Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/download) or later
- Visual Studio 2022 or VS Code (recommended for development)
- An MCP-compatible client (e.g., [Claude Desktop](https://claude.ai/download), Cursor, VS Code + MCP extension, etc.)

---

## Installation

### Step 1: Clone the repository

```bash
cd D:\Source\RoslynMCP\RoslynMcpServer
```

### Step 2: Restore and build

```bash
dotnet restore
dotnet build
```

### Step 3: Test the server (optional)

```bash
dotnet run
```

---

## Quick Setup

### Windows

Run the PowerShell setup script:

```powershell
.\setup.ps1
```

### Linux/macOS

Test your installation:

```bash
./test-installation.sh
```

---

## Connecting to an MCP Client

The server runs as a long-lived process. You configure it in your client's MCP servers configuration file (typically `~/.config/claude/mcp_config.json`, `%APPDATA%/Claude/claude_desktop_config.json`, etc.).

### Example: Claude Desktop Configuration

Add this block to your `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "roslyn-code-navigator": {
      "command": "dotnet",
      "args": [
        "run", 
        "--project", 
        "./RoslynMcpServer"
      ],
      "env": {
        "DOTNET_ENVIRONMENT": "Production",
        "LOG_LEVEL": "Information"
      }
    }
  }
}
```

### Example: Using a Built Executable

If you've built the project and want to use the standalone executable:

```json
{
  "mcpServers": {
    "roslyn-code-navigator": {
      "command": "./RoslynMcpServer/bin/Debug/net10.0/RoslynMcpServer.exe",
      "args": [],
      "env": {
        "DOTNET_ENVIRONMENT": "Production"
      }
    }
  }
}
```

> **Note:** Replace paths with your actual project location. Use absolute paths and escape backslashes (`\\`) when referencing Windows paths in JSON.

### Example: Cursor MCP Configuration

For [Cursor](https://cursor.com), the same configuration applies — edit `~/.config/cursor/mcp.json` or equivalent to add a server entry pointing to this process.

---

## Available Tools

Once connected, the following tools are available:

| Tool | Description |
|------|-------------|
| `search_symbols` | Find symbols by wildcard pattern (e.g. `*Service`, `Get*`) |
| `find_references` | Get all references to a specific symbol |
| `get_symbol_info` | Retrieve detailed info about a type or member |
| `break_cache` | Reload .sln file and clear the internal cache |
| `get_symbol_source` | Get the actual source code of a symbol with line numbers |
| `find_implementations` | Find all classes implementing an interface or overriding a method |
| `get_hierarchy` | Get base/derived types for any class, struct, or interface |
| `compile_check` | Compile-check the solution and report errors/warnings |
| `list_projects` | List all projects in a solution with their target frameworks |
| `search_code` | Search C# source files using regular expressions |
| `analyze_dependencies` | Analyze project dependencies and usage patterns |
| `analyze_code_complexity` | Find methods exceeding a complexity threshold |
| `rough_decompile` | Rough-decompile .NET assemblies to inspect compiled code |

---

## Tool Parameters

### `search_symbols`

- `pattern`: Wildcard pattern using `*` (any characters) and `?` (single character)
- `solutionPath`: Absolute path to the `.sln` file
- `symbolTypes`: Comma-separated list: `class`, `interface`, `method`, `property`, `field`
- `ignoreCase`: Case-insensitive search (`true` by default)

### `find_references`

- `symbolName`: Exact name of the symbol to find references for
- `solutionPath`: Absolute path to the `.sln` file
- `includeDefinition`: Include the definition in results (default: `true`)

### `get_symbol_info`

- `symbolName`: Symbol name or fully qualified name (`Namespace.TypeName`)
- `solutionPath`: Absolute path to the `.sln` file

### `break_cache`

- `solutionPath`: Absolute path to the `.sln` file — clears the in-memory and persistent cache for this solution. Useful after modifying source files.

### `get_symbol_source`

- `symbolName`: Exact symbol name or fully qualified name
- `solutionPath`: Absolute path to the `.sln` file

### `find_implementations`

- `symbolName`: Name of an interface, abstract class, or virtual method/property to find implementations for
- `solutionPath`: Absolute path to the `.sln` file

### `get_hierarchy`

- `symbolName`: Fully qualified type name (e.g. `System.Collections.Generic.List<T>`)
- `solutionPath`: Absolute path to the `.sln` file

### `compile_check`

- `solutionPath`: Absolute path to the `.sln` file
- `projectName` *(optional)*: Only check this specific project by name

### `list_projects`

- `solutionPath`: Absolute path to the `.sln` file

### `search_code`

- `pattern`: Regular expression to search for in C# source files (line-based)
- `solutionPath`: Absolute path to the `.sln` file
- `ignoreCase`: Case-insensitive matching (default: `true`)
- `maxResults`: Maximum number of matches to return (default: `50`)

### `analyze_dependencies`

- `solutionPath`: Absolute path to the `.sln` file
- `maxDepth`: Maximum depth for dependency analysis (default: `3`)

### `analyze_code_complexity`

- `solutionPath`: Absolute path to the `.sln` file
- `threshold`: Cyclomatic complexity threshold, 1–10 (default: `5`)

### `rough_decompile`

- `solutionPath`: Absolute path to the `.sln` file (used as search root for assembly name lookups)
- `fileToDecompile`: Full path or just the assembly name (e.g. `Newtonsoft.Json.dll`). Accepts a full path, or an assembly name that will be searched in the solution's `bin/` folders and NuGet packages folder.

---

## Development & Testing

### MCP Inspector

For rapid development and testing without a full IDE client:

```bash
npm install -g @modelcontextprotocol/inspector
npx @modelcontextprotocol/inspector dotnet run --project D:\Source\RoslynMCP\RoslynMcpServer
```

This launches the server in inspector mode — open the browser window that appears to interact with tools via a friendly UI.

### Debugging

The server logs all operations by default (level controlled by `LOG_LEVEL`). Check console output for detailed diagnostics.

---

## Performance Considerations

- **Large Solutions**: Caching + incremental analysis keep memory and CPU usage reasonable
- **First Run**: Expect a one-time cache population cost on startup or after cache invalidation
- **Redis Option**: For distributed deployments, configure `REDIS_HOST`/`REDIS_PORT` to use Redis as the shared cache backend

---

## Configuration Environment Variables

| Variable | Description | Default |
|----------|-------------|---------|
| `DOTNET_ENVIRONMENT` | Runtime environment (`Development` / `Production`) | `Production` |
| `LOG_LEVEL` | Logging level: `Debug`, `Information`, `Warning`, `Error` | `Information` |
| `CACHE_ENABLED` | Enable/disable in-memory caching | `true` |
| `REDIS_HOST` | Redis server hostname (for distributed cache) | `localhost` |
| `REDIS_PORT` | Redis server port | `6379` |

---

## Security

The server includes:

- Path validation to prevent directory traversal attacks
- Input sanitization for search patterns and symbols
- File extension validation before opening files
- Safe error handling that avoids leaking internal state in exceptions
- Deterministic disposal of Roslyn compilation resources via `using` blocks

---

## Troubleshooting

### Common Issues

| Problem | Solution |
|---------|----------|
| **MSBuild not found** | Install [.NET 10.0 SDK](https://dotnet.microsoft.com/download) or [Visual Studio Build Tools](https://visualstudio.microsoft.com/downloads/) |
| **Solution file not found** | Verify the `.sln` path is absolute and correct; the folder must contain a valid solution file |
| **Server doesn't appear in client** | Check JSON syntax, restart the MCP client, ensure the process is running |
| **Performance issues on large solutions** | Increase `LOG_LEVEL=Debug` to diagnose; consider enabling Redis cache or increasing timeouts |
| **Cache needs invalidation** | Set `CACHE_ENABLED=false` temporarily, or use the `break_cache` tool via inspector |

### Logs

Enable verbose logging with:

```bash
export LOG_LEVEL=Debug   # Linux/macOS
$env:LOG_LEVEL="Debug"   # Windows PowerShell
```

---

## Architecture Overview

The server is organized into layers:

- **MCP Server Layer** — Handles transport (stdin/stdout), tool invocation, and streaming responses
- **Roslyn Integration Layer** — Manages `Workspace` + `Compilation` lifecycle, handles symbol resolution
- **Search Engine Layer** — Implements pattern matching against the Roslyn symbol table
- **Caching Layer** — Multi-tier cache (memory-first, optional Redis) keyed by solution path and query parameters
- **Security Layer** — Validates all inputs before delegating to lower layers

---

## License

This project is licensed under the [MIT License](LICENSE).

---

## Authors

- **Christopher Arquiza** — Original author of the Roslyn MCP Server concept  
- **Edward Collins** — Forked and actively maintained this project (November 2026)

The original Roslyn MCP Server was created by Christopher Arquiza as an open-source demonstration of AI-powered code navigation via Model Context Protocol. This fork continues development with enhanced capabilities including assembly decompilation, improved caching strategies, expanded tooling, and broader client support beyond Claude Desktop.

---

## Contributing

Contributions are welcome! Whether it's a bug fix, new feature, documentation improvement, or test coverage — please submit a Pull Request.

For major changes, open an issue first to discuss the approach.

See [CONTRIBUTING.md](CONTRIBUTING.md) for details on our code of conduct and PR guidelines.

---

## Changelog

### v1.4.0 (November 2026)
- Added assembly decompilation support (`rough_decompile` tool)
- Enhanced caching with MemoryCache + optional Redis backend
- Fixed interface implementation detection bugs in `FindImplementations`
- Improved error handling and logging across all tools
- Replaced `Microsoft.CodeAnalysis.CSharp.Scripting` dependency to reduce bundle size

### v1.3.0 (November 2026)
- Added code complexity analysis tool (`analyze_code_complexity`)
- Refined dependency analysis with configurable depth parameter
- Performance optimizations for large solutions (>50 projects)

### v1.0.0 (Original Release)
- Initial release by Christopher Arquiza with core tools: search, references, symbol info