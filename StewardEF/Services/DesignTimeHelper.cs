namespace StewardEF.Services;

using Spectre.Console;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class DesignTimeHelper
{
    internal class DifferResult
    {
        public bool Success { get; init; }
        public string? MigrationCode { get; init; }
        public string? Error { get; init; }
    }

    internal class ProjectContext
    {
        public required string ProjectPath { get; init; }
        public required string TargetFramework { get; init; }
        public required string EfCoreVersion { get; init; }
        public required string DbContextFullTypeName { get; init; }
        public required string MigrationFullTypeName { get; init; }
        public required string UserAssemblyName { get; init; }
    }

    /// <summary>
    /// Discovers the user's project context by parsing the .csproj and designer files.
    /// </summary>
    internal static ProjectContext? DiscoverProjectContext(
        string migrationsDirectory,
        string? explicitProjectPath,
        string targetDesignerFilePath)
    {
        var projectPath = MigrationFileManager.FindProjectFile(migrationsDirectory, explicitProjectPath);
        if (projectPath == null)
        {
            AnsiConsole.MarkupLine("[red]Could not find project file. Use -p to specify the path.[/]");
            return null;
        }

        var projectContent = File.ReadAllText(projectPath);

        var tfm = ExtractTargetFramework(projectContent);
        if (tfm == null)
        {
            AnsiConsole.MarkupLine("[red]Could not determine target framework from project file.[/]");
            return null;
        }

        var efVersion = ExtractEfCoreVersion(projectContent);
        if (efVersion == null)
        {
            AnsiConsole.MarkupLine("[yellow]Could not determine EF Core version from project file. Trying 9.0.0.[/]");
            efVersion = "9.0.0";
        }

        var designerContent = File.ReadAllText(targetDesignerFilePath);

        var dbContextType = ExtractDbContextType(designerContent);
        if (dbContextType == null)
        {
            AnsiConsole.MarkupLine("[red]Could not extract DbContext type from designer file.[/]");
            return null;
        }

        var migrationFullType = ExtractMigrationFullType(designerContent);
        if (migrationFullType == null)
        {
            AnsiConsole.MarkupLine("[red]Could not extract migration type from designer file.[/]");
            return null;
        }

        var assemblyName = ExtractAssemblyName(projectContent)
                          ?? Path.GetFileNameWithoutExtension(projectPath);

        return new ProjectContext
        {
            ProjectPath = projectPath,
            TargetFramework = tfm,
            EfCoreVersion = efVersion,
            DbContextFullTypeName = dbContextType,
            MigrationFullTypeName = migrationFullType,
            UserAssemblyName = assemblyName
        };
    }

    /// <summary>
    /// Generates a temporary helper project, runs it, and returns the differ result.
    /// </summary>
    internal static DifferResult GenerateAndRun(ProjectContext context)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"steward-helper-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Generate helper project files
            GenerateHelperProject(tempDir, context);

            // Build the helper project
            var buildResult = RunProcess("dotnet", $"build \"{Path.Combine(tempDir, "StewardHelper.csproj")}\" -c Release --nologo -v q", tempDir);
            if (!buildResult.Success)
            {
                return new DifferResult
                {
                    Success = false,
                    Error = $"Failed to build helper project:\n{buildResult.Error}"
                };
            }

            // Run the helper project
            var runResult = RunProcess("dotnet", $"run --project \"{Path.Combine(tempDir, "StewardHelper.csproj")}\" -c Release --no-build", tempDir);

            // Parse the output
            return ParseHelperOutput(runResult.Output);
        }
        finally
        {
            // Clean up
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }

    private static void GenerateHelperProject(string tempDir, ProjectContext context)
    {
        // Load templates from embedded resources
        var assembly = Assembly.GetExecutingAssembly();

        var csprojTemplate = LoadEmbeddedResource(assembly, "StewardEF.Templates.HelperProject.csproj.template");
        var programTemplate = LoadEmbeddedResource(assembly, "StewardEF.Templates.HelperProgram.cs.template");

        // Fill in the csproj template
        var csprojContent = csprojTemplate
            .Replace("{TargetFramework}", context.TargetFramework)
            .Replace("{UserProjectPath}", context.ProjectPath)
            .Replace("{EfCoreVersion}", context.EfCoreVersion);

        File.WriteAllText(Path.Combine(tempDir, "StewardHelper.csproj"), csprojContent);

        // Fill in the program template
        var programContent = programTemplate
            .Replace("{DbContextFullTypeName}", context.DbContextFullTypeName)
            .Replace("{MigrationFullTypeName}", context.MigrationFullTypeName)
            .Replace("{UserAssemblyName}", context.UserAssemblyName);

        File.WriteAllText(Path.Combine(tempDir, "Program.cs"), programContent);
    }

    private static string LoadEmbeddedResource(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource not found: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Extracts the first TargetFramework from a .csproj file.
    /// Handles both TargetFramework and TargetFrameworks (multi-targeting).
    /// </summary>
    internal static string? ExtractTargetFramework(string csprojContent)
    {
        // Try TargetFramework (single)
        var match = Regex.Match(csprojContent, @"<TargetFramework>([^<]+)</TargetFramework>");
        if (match.Success)
            return match.Groups[1].Value.Trim();

        // Try TargetFrameworks (multi) — take the first
        match = Regex.Match(csprojContent, @"<TargetFrameworks>([^<]+)</TargetFrameworks>");
        if (match.Success)
        {
            var frameworks = match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries);
            return frameworks.FirstOrDefault()?.Trim();
        }

        return null;
    }

    /// <summary>
    /// Extracts the EF Core version from a .csproj file.
    /// Checks for direct Microsoft.EntityFrameworkCore reference or common provider packages.
    /// </summary>
    internal static string? ExtractEfCoreVersion(string csprojContent)
    {
        // Direct EF Core reference
        var packages = new[]
        {
            "Microsoft.EntityFrameworkCore.Design",
            "Microsoft.EntityFrameworkCore",
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            "Microsoft.EntityFrameworkCore.SqlServer",
            "Microsoft.EntityFrameworkCore.Sqlite",
            "Pomelo.EntityFrameworkCore.MySql"
        };

        foreach (var package in packages)
        {
            var pattern = $@"<PackageReference\s+Include=""{Regex.Escape(package)}""\s+Version=""([^""]+)""";
            var match = Regex.Match(csprojContent, pattern, RegexOptions.IgnoreCase);
            if (match.Success)
                return match.Groups[1].Value;
        }

        return null;
    }

    /// <summary>
    /// Extracts the AssemblyName from a .csproj file, or returns null to fall back to filename.
    /// </summary>
    internal static string? ExtractAssemblyName(string csprojContent)
    {
        var match = Regex.Match(csprojContent, @"<AssemblyName>([^<]+)</AssemblyName>");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    /// <summary>
    /// Extracts the DbContext full type name from a designer file.
    /// Looks for [DbContext(typeof(MyNamespace.MyDbContext))]
    /// </summary>
    internal static string? ExtractDbContextType(string designerContent)
    {
        var match = Regex.Match(designerContent, @"\[DbContext\(typeof\(([^)]+)\)\)\]");
        if (match.Success)
        {
            var typeName = match.Groups[1].Value.Trim();

            // If the type name is not fully qualified, try to qualify it from the using statements
            if (!typeName.Contains('.'))
            {
                // Look for the namespace in using statements
                var namespaceMatch = Regex.Match(designerContent, @"namespace\s+([\w.]+)");
                if (namespaceMatch.Success)
                {
                    // The DbContext is likely in the project's namespace, but we can't know for sure.
                    // Return unqualified and let the helper resolve it.
                }
            }

            return typeName;
        }

        return null;
    }

    /// <summary>
    /// Extracts the migration's full type name from its designer file.
    /// Combines the namespace with the class name from the partial class declaration.
    /// </summary>
    internal static string? ExtractMigrationFullType(string designerContent)
    {
        var namespaceMatch = Regex.Match(designerContent, @"namespace\s+([\w.]+)");
        var classMatch = Regex.Match(designerContent, @"partial\s+class\s+([\w_]+)");

        if (namespaceMatch.Success && classMatch.Success)
        {
            return $"{namespaceMatch.Groups[1].Value}.{classMatch.Groups[1].Value}";
        }

        return null;
    }

    private static (bool Success, string Output, string Error) RunProcess(string fileName, string arguments, string workingDirectory)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory
            };

            using var process = Process.Start(startInfo);
            if (process == null)
                return (false, "", "Failed to start process");

            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            return (process.ExitCode == 0, output, error);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    private static DifferResult ParseHelperOutput(string output)
    {
        // Find the output between markers
        var startMarker = "---STEWARD_OUTPUT_START---";
        var endMarker = "---STEWARD_OUTPUT_END---";

        var startIndex = output.IndexOf(startMarker, StringComparison.Ordinal);
        var endIndex = output.IndexOf(endMarker, StringComparison.Ordinal);

        if (startIndex == -1 || endIndex == -1)
        {
            return new DifferResult
            {
                Success = false,
                Error = $"Could not find output markers in helper output.\nFull output:\n{output}"
            };
        }

        var jsonStr = output.Substring(startIndex + startMarker.Length, endIndex - startIndex - startMarker.Length).Trim();

        try
        {
            using var doc = JsonDocument.Parse(jsonStr);
            var root = doc.RootElement;

            var success = root.GetProperty("Success").GetBoolean();

            if (success)
            {
                return new DifferResult
                {
                    Success = true,
                    MigrationCode = root.GetProperty("MigrationCode").GetString()
                };
            }
            else
            {
                return new DifferResult
                {
                    Success = false,
                    Error = root.GetProperty("Error").GetString()
                };
            }
        }
        catch (Exception ex)
        {
            return new DifferResult
            {
                Success = false,
                Error = $"Failed to parse helper output JSON: {ex.Message}\nJSON: {jsonStr}"
            };
        }
    }
}
