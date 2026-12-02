using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Microsoft.Build.Locator;
using RoslynMcpServer.Services;

namespace RoslynMcpServer
{
    class Program
    {
        static async Task Main(string[] args)
        {
            // Create a temporary logger for early initialization
            using var loggerFactory = LoggerFactory.Create(builder =>
                builder.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Information));
            var tempLogger = loggerFactory.CreateLogger<Program>();

            // Register MSBuild before any workspace operations
            // This is required for Roslyn to find MSBuild
            if (!MSBuildLocator.IsRegistered)
            {
                try
                {
                    MSBuildLocator.RegisterDefaults();
                    tempLogger.LogInformation("MSBuild registered successfully");
                }
                catch (Exception ex)
                {

                    var msbuildPath = FindMsBuildDirectory();
                    if (msbuildPath != null)
                    {
                        MSBuildLocator.RegisterMSBuildPath(msbuildPath);
                        tempLogger.LogInformation("MSBuild registered from discovered path: {Path}", msbuildPath);
                    }
                    else
                    {
                        // we only care if register defaults failed if the backup also failed

                        // RegisterDefaults can fail on partial VS installs where the
                        // expected Bin layout is missing. Fall back to discovering a
                        // usable MSBuild directory ourselves and registering it directly.
                        tempLogger.LogWarning(ex, "RegisterDefaults failed: {Message}. Attempting manual discovery.", ex.Message);

                        tempLogger.LogError(
                            "Failed to register MSBuild and no installation could be found. Install Visual Studio 2019/2022 or the .NET SDK.");
                        Environment.Exit(1);
                    }
                }
            }

            var builder = Host.CreateApplicationBuilder(args);

            // Configure logging for MCP integration - ensure all logs go to stderr
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(options =>
            {
                options.LogToStandardErrorThreshold = LogLevel.Trace; // All logs to stderr
            });

            // Register services
            builder.Services.AddSingleton<CodeAnalysisService>();
            builder.Services.AddSingleton<SymbolSearchService>();
            builder.Services.AddSingleton<AssemblyDecompilerService>();
            builder.Services.AddSingleton<SecurityValidator>();
            builder.Services.AddSingleton<DiagnosticLogger>();
            builder.Services.AddSingleton<IncrementalAnalyzer>();
            builder.Services.AddSingleton<IPersistentCache, FilePersistentCache>();
            builder.Services.AddSingleton<MultiLevelCacheManager>();
            builder.Services.AddMemoryCache();

            // Configure MCP server
            try
            {
                builder.Services
                    .AddMcpServer()
                    .WithStdioServerTransport()
                    .WithToolsFromAssembly();

                var host = builder.Build();

                var logger = host.Services.GetRequiredService<ILogger<Program>>();
                logger.LogInformation("Starting Roslyn MCP Server...");

                await host.RunAsync();
            }
            catch (Exception ex)
            {
                tempLogger.LogError(ex, "Failed to start MCP server: {Message}", ex.Message);
                Environment.Exit(1);
            }
        }

        /// <summary>
        /// Discovers a directory containing Microsoft.Build.dll when the default
        /// MSBuildLocator detection fails (e.g. partial Visual Studio installs).
        /// Checks VS installations via vswhere first, then .NET SDKs as fallback.
        /// </summary>
        static string? FindMsBuildDirectory()
        {
            // 1) Visual Studio installations (via vswhere)
            var vswherePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "Visual Studio", "Installer", "vswhere.exe");

            if (File.Exists(vswherePath))
            {
                try
                {
                    using var proc = Process.Start(new ProcessStartInfo(vswherePath,
                        "-latest -prerelease -requires Microsoft.Component.MSBuild -property installationPath")
                    {
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });

                    if (proc != null)
                    {
                        string? line;
                        while ((line = proc.StandardOutput.ReadLine()) != null)
                        {
                            var installPath = line.Trim();
                            if (installPath.Length == 0) continue;

                            foreach (var candidate in new[]
                            {
                                Path.Combine(installPath, "MSBuild", "Current", "Bin"),
                                Path.Combine(installPath, "MSBuild", "Current", "Bin", "amd64")
                            })
                            {
                                if (Directory.Exists(candidate) &&
                                    File.Exists(Path.Combine(candidate, "Microsoft.Build.dll")))
                                {
                                    return candidate;
                                }
                            }
                        }

                        proc.WaitForExit();
                    }
                }
                catch
                {
                    // Fall through to the .NET SDK search below.
                }
            }

            // 2) .NET SDK MSBuild (newest installed SDK first)
            var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (string.IsNullOrEmpty(dotnetRoot))
            {
                dotnetRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            }

            var sdkDir = Path.Combine(dotnetRoot, "sdk");
            if (!Directory.Exists(sdkDir)) return null;

            foreach (var version in Directory.EnumerateDirectories(sdkDir)
                         .Select(d => new { Name = Path.GetFileName(d), FullPath = d })
                         .OrderByDescending(x => x.Name))
            {
                var candidate = version.FullPath;
                if (File.Exists(Path.Combine(candidate, "Microsoft.Build.dll")))
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}