namespace StewardEF.Commands;

using Spectre.Console;
using Spectre.Console.Cli;
using StewardEF.Services;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

internal class SquashMigrationsCommand : Command<SquashMigrationsCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "[MigrationsDirectory]")]
        public string? MigrationsDirectory { get; set; }

        [CommandOption("-y|--year")]
        public int? Year { get; set; }

        [CommandOption("-t|--target")]
        public string? TargetMigration { get; set; }

        [CommandOption("--skip-sql")]
        [Description("Skip automatic SQL conversion for migrations with rename operations")]
        public bool SkipSqlConversion { get; set; }

        [CommandOption("--differ")]
        [Description("Use model-differ-based squashing for clean migrations (requires project build)")]
        public bool UseDiffer { get; set; }

        [CommandOption("-p|--project")]
        [Description("Path to project file (used with --differ mode)")]
        public string? ProjectPath { get; set; }

        [CommandOption("--fixup-script")]
        [Description("Write SQL fixup script for existing databases to this path")]
        public string? FixupScriptPath { get; set; }
    }

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var directory = settings.MigrationsDirectory
                        ?? AnsiConsole.Ask<string>("[green]Enter the migrations directory path:[/]");

        if (string.IsNullOrWhiteSpace(directory))
        {
            AnsiConsole.MarkupLine("[red]The specified directory is invalid.[/]");
            return 1;
        }

        if (!Directory.Exists(directory))
        {
            AnsiConsole.MarkupLine("[red]The specified directory does not exist.[/]");
            return 1;
        }

        if (settings.UseDiffer)
            SquashMigrationsWithDiffer(directory, settings);
        else
            SquashMigrations(directory, settings.Year, settings.TargetMigration, settings.SkipSqlConversion);

        return 0;
    }

    static void SquashMigrations(string directory, int? year, string? targetMigration, bool skipSqlConversion)
    {
        // Get all .cs files including Designer.cs files
        var files = Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f)
            .ToList();

        // Filter out the snapshot file
        var migrationFiles = files
            .Where(f => !Path.GetFileName(f).EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToList();

        if (year.HasValue)
        {
            migrationFiles = migrationFiles
                .Where(f => MigrationFileManager.ParseYearFromFileName(f) == year.Value)
                .ToList();
        }

        if (targetMigration != null)
        {
            migrationFiles = migrationFiles
                .TakeWhile(f => !Path.GetFileName(f).Contains(targetMigration, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (migrationFiles.Count == 0)
        {
            AnsiConsole.MarkupLine("[red]No migration files found to squash.[/]");
            return;
        }

        AnsiConsole.MarkupLine($"[yellow]Squashing {migrationFiles.Count} migration files...[/]");

        // Get the first migration file
        var firstMigrationFile = migrationFiles.First();

        // STEP 1: Always do standard C# code squashing first
        var upResult = GetAggregatedMethodContent(migrationFiles, "Up", collectUsings: true);
        var downResult = GetAggregatedMethodContent(migrationFiles.AsEnumerable().Reverse(), "Down", collectUsings: true);

        var firstMigrationLines = File.ReadAllLines(firstMigrationFile).ToList();

        MigrationFileManager.ReplaceMethodContent(firstMigrationLines, "Up", upResult.AggregatedContent);
        MigrationFileManager.ReplaceMethodContent(firstMigrationLines, "Down", downResult.AggregatedContent);

        var allUsingStatements = new HashSet<string>(upResult.UsingStatements);
        foreach (var usingStmt in downResult.UsingStatements)
        {
            allUsingStatements.Add(usingStmt);
        }
        UpdateUsingStatements(firstMigrationLines, allUsingStatements);

        File.WriteAllLines(firstMigrationFile, firstMigrationLines);

        // STEP 2: Update designer file
        var latestDesignerFile = migrationFiles
            .Where(f => Path.GetFileName(f).EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .LastOrDefault();

        var newDesignerFileName = Path.Combine(directory, Path.GetFileNameWithoutExtension(firstMigrationFile) + ".Designer.cs");

        if (latestDesignerFile != null)
        {
            // Only move if the designer file is different
            if (!string.Equals(latestDesignerFile, newDesignerFileName, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(newDesignerFileName))
                {
                    File.Delete(newDesignerFileName);
                }
                File.Move(latestDesignerFile, newDesignerFileName);
            }

            // Update the class name and migration attribute in the designer file
            UpdateDesignerFile(newDesignerFileName, firstMigrationFile);
        }

        // STEP 3: Delete other migration files
        var filesToDelete = migrationFiles.Skip(2).ToList();
        foreach (var file in filesToDelete)
        {
            File.Delete(file);
        }

        AnsiConsole.MarkupLine($"[green]Migrations squashed successfully! {Emoji.Known.Sparkles}[/]");

        // STEP 4: Check if the squashed migration has rename operations
        if (HasProblematicRenameOperations(new[] { firstMigrationFile }))
        {
            if (skipSqlConversion)
            {
                AnsiConsole.MarkupLine("[yellow]⚠ Warning: Detected rename operations (RenameColumn, RenameTable, or RenameIndex) in squashed migration[/]");
                AnsiConsole.MarkupLine("[yellow]  SQL conversion was skipped due to --skip-sql flag[/]");
                AnsiConsole.MarkupLine("[yellow]  The squashed migration may have issues when applied to a fresh database[/]");
                return;
            }

            AnsiConsole.MarkupLine("[yellow]⚠ Detected rename operations in squashed migration[/]");
            AnsiConsole.MarkupLine("[yellow]Converting to SQL script format...[/]");

            // Try to find the project file
            var projectPath = MigrationFileManager.FindProjectFile(directory);
            if (projectPath != null)
            {
                AnsiConsole.MarkupLine($"[dim]Found project: {Path.GetFileName(projectPath)}[/]");

                // Generate SQL from the squashed migration
                var migrationId = MigrationFileManager.ExtractMigrationId(newDesignerFileName);
                if (migrationId != null)
                {
                    var upSql = MigrationFileManager.ExecuteEfScript("0", migrationId, projectPath);
                    var downSql = MigrationFileManager.ExecuteEfScript(migrationId, "0", projectPath);

                    if (upSql != null && downSql != null)
                    {
                        ReplaceWithSqlScript(firstMigrationFile, upSql, downSql);
                        AnsiConsole.MarkupLine("[green]✓ Successfully converted to SQL format[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine("[yellow]⚠ Failed to generate SQL scripts[/]");
                        AnsiConsole.MarkupLine("[yellow]Squashed migration kept in C# format (may have issues on fresh database)[/]");
                    }
                }
                else
                {
                    AnsiConsole.MarkupLine("[yellow]⚠ Could not extract migration ID[/]");
                    AnsiConsole.MarkupLine("[yellow]Squashed migration kept in C# format (may have issues on fresh database)[/]");
                }
            }
            else
            {
                AnsiConsole.MarkupLine("[yellow]⚠ Could not find project file for SQL generation[/]");
                AnsiConsole.MarkupLine("[yellow]Squashed migration kept in C# format (may have issues on fresh database)[/]");
            }
        }
    }

    static void SquashMigrationsWithDiffer(string directory, Settings settings)
    {
        // Phase 1: File Discovery & Filtering
        var allFiles = Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f)
            .ToList();

        var snapshotFile = allFiles.FirstOrDefault(f =>
            Path.GetFileName(f).EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase));

        // Get migration files (non-designer, non-snapshot) for filtering
        var migrationFiles = allFiles
            .Where(f => !Path.GetFileName(f).EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToList();

        if (settings.Year.HasValue)
        {
            migrationFiles = migrationFiles
                .Where(f => MigrationFileManager.ParseYearFromFileName(f) == settings.Year.Value)
                .ToList();
        }

        if (settings.TargetMigration != null)
        {
            migrationFiles = migrationFiles
                .TakeWhile(f => !Path.GetFileName(f).Contains(settings.TargetMigration, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (migrationFiles.Count == 0)
        {
            AnsiConsole.MarkupLine("[red]No migration files found to squash.[/]");
            return;
        }

        var totalMigrationsOriginal = allFiles.Count(f =>
            !Path.GetFileName(f).EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase) &&
            !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase));

        // Phase 2: Determine Target Migration
        var targetMigrationFile = migrationFiles.Last();
        var targetDesignerFile = MigrationFileManager.GetDesignerFilePath(targetMigrationFile);

        if (!File.Exists(targetDesignerFile))
        {
            AnsiConsole.MarkupLine($"[red]Designer file not found for target migration: {Path.GetFileName(targetDesignerFile)}[/]");
            return;
        }

        var targetMigrationId = MigrationFileManager.ExtractMigrationId(targetDesignerFile);
        if (targetMigrationId == null)
        {
            AnsiConsole.MarkupLine("[red]Could not extract migration ID from target designer file.[/]");
            return;
        }

        var targetFileName = Path.GetFileNameWithoutExtension(targetMigrationFile);
        var targetClassName = MigrationFileManager.ExtractMigrationClassName(targetFileName);

        AnsiConsole.MarkupLine($"[yellow]Squashing {migrationFiles.Count} migrations into {targetMigrationId} using model differ...[/]");

        // Phase 3: Save Migration Sources In Memory (for SqlOperation scanning)
        var savedSources = new Dictionary<string, string>();
        foreach (var file in migrationFiles)
        {
            savedSources[file] = File.ReadAllText(file);
            var designer = MigrationFileManager.GetDesignerFilePath(file);
            if (File.Exists(designer))
                savedSources[designer] = File.ReadAllText(designer);
        }

        string? snapshotContent = snapshotFile != null ? File.ReadAllText(snapshotFile) : null;

        // Phase 4: Discover Project Context & Run Helper
        AnsiConsole.MarkupLine("[dim]Discovering project context...[/]");
        var context = DesignTimeHelper.DiscoverProjectContext(directory, settings.ProjectPath, targetDesignerFile);
        if (context == null)
            return;

        AnsiConsole.MarkupLine($"[dim]Project: {Path.GetFileName(context.ProjectPath)} ({context.TargetFramework}, EF Core {context.EfCoreVersion})[/]");

        DesignTimeHelper.DifferResult? differResult = null;
        AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .Start("[yellow]Building project and running model differ...[/]", _ =>
            {
                differResult = DesignTimeHelper.GenerateAndRun(context);
            });

        if (differResult == null || !differResult.Success)
        {
            AnsiConsole.MarkupLine($"[red]Model differ failed: {differResult?.Error ?? "Unknown error"}[/]");
            return;
        }

        if (string.IsNullOrWhiteSpace(differResult.MigrationCode))
        {
            AnsiConsole.MarkupLine("[red]Model differ produced empty migration code.[/]");
            return;
        }

        // Phase 5: SqlOperation Classification
        var classificationResult = SqlOperationClassifier.ClassifyMigrationSqlOperations(savedSources, snapshotContent);

        // Phase 6: Write Squashed Migration
        // The differ returns a complete migration file. We need to adjust:
        // - Replace the placeholder namespace/class with the target migration's
        // - Append preserved SqlOperations to Up()
        var migrationCode = differResult.MigrationCode;

        // Replace placeholder namespace with the migration's actual namespace
        var designerContent = savedSources.GetValueOrDefault(targetDesignerFile) ?? File.ReadAllText(targetDesignerFile);
        var namespaceMatch = Regex.Match(designerContent, @"namespace\s+([\w.]+)");
        if (namespaceMatch.Success)
        {
            var targetNamespace = namespaceMatch.Groups[1].Value;
            migrationCode = Regex.Replace(migrationCode, @"namespace\s+Migrations", $"namespace {targetNamespace}");
        }

        // Replace placeholder class name
        migrationCode = Regex.Replace(migrationCode, @"partial class SquashedMigration", $"partial class {targetClassName}");

        // Append preserved SQL operations to Up() method
        if (classificationResult.Preserved.Count > 0)
        {
            var sqlAppend = new StringBuilder();
            sqlAppend.AppendLine();
            sqlAppend.AppendLine("            // Preserved SQL operations from original migrations");
            foreach (var op in classificationResult.Preserved)
            {
                sqlAppend.AppendLine($"            // From: {op.SourceFile}");
                sqlAppend.AppendLine($"            {op.MigrationBuilderCall}");
            }

            // Insert before the closing brace of the Up() method
            var upMethodEnd = FindMethodClosingBrace(migrationCode, "Up");
            if (upMethodEnd >= 0)
            {
                migrationCode = migrationCode.Insert(upMethodEnd, sqlAppend.ToString());
            }
        }

        // Prepend preserved SQL operations to Down() method (rollback for custom SQL)
        if (classificationResult.PreservedDown.Count > 0)
        {
            var sqlPrepend = new StringBuilder();
            sqlPrepend.AppendLine("            // Preserved SQL rollback operations from original migrations");
            foreach (var op in classificationResult.PreservedDown.AsEnumerable().Reverse())
            {
                sqlPrepend.AppendLine($"            // From: {op.SourceFile}");
                sqlPrepend.AppendLine($"            {op.MigrationBuilderCall}");
            }
            sqlPrepend.AppendLine();

            // Insert after the opening brace of the Down() method
            var downSignature = "protected override void Down(MigrationBuilder migrationBuilder)";
            var downSigIndex = migrationCode.IndexOf(downSignature, StringComparison.Ordinal);
            if (downSigIndex >= 0)
            {
                var openBrace = migrationCode.IndexOf('{', downSigIndex + downSignature.Length);
                if (openBrace >= 0)
                {
                    var insertPos = migrationCode.IndexOf('\n', openBrace);
                    if (insertPos >= 0)
                    {
                        migrationCode = migrationCode.Insert(insertPos + 1, sqlPrepend.ToString());
                    }
                }
            }
        }

        // Write the squashed migration file and clean up, with rollback on failure
        var newDesignerContent = designerContent;
        newDesignerContent = Regex.Replace(newDesignerContent,
            @"\[Migration\(\s*""[^""]*""\s*\)\]",
            $"[Migration(\"{targetMigrationId}\")]");

        var filesToDelete = new List<string>();
        foreach (var file in migrationFiles)
        {
            if (!string.Equals(file, targetMigrationFile, StringComparison.OrdinalIgnoreCase))
            {
                filesToDelete.Add(file);
                var designer = MigrationFileManager.GetDesignerFilePath(file);
                if (File.Exists(designer))
                    filesToDelete.Add(designer);
            }
        }

        try
        {
            File.WriteAllText(targetMigrationFile, migrationCode);
            File.WriteAllText(targetDesignerFile, newDesignerContent);

            foreach (var file in filesToDelete)
            {
                File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error during file write/cleanup: {ex.Message}[/]");
            AnsiConsole.MarkupLine("[yellow]Restoring original migration files...[/]");

            // Restore all files from savedSources
            foreach (var (path, content) in savedSources)
            {
                try { File.WriteAllText(path, content); }
                catch { /* best effort */ }
            }

            AnsiConsole.MarkupLine("[yellow]Original files restored. No changes were made.[/]");
            return;
        }

        // Phase 8: Fixup Script
        var fixupSql = $"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" < '{targetMigrationId}';";

        if (!string.IsNullOrWhiteSpace(settings.FixupScriptPath))
        {
            File.WriteAllText(settings.FixupScriptPath, fixupSql + Environment.NewLine);
            AnsiConsole.MarkupLine($"[dim]Fixup script written to: {settings.FixupScriptPath}[/]");
        }

        // Phase 9: Savings Report
        var remainingMigrations = totalMigrationsOriginal - migrationFiles.Count + 1; // +1 for the squashed migration
        var totalAfter = remainingMigrations;

        AnsiConsole.MarkupLine("");
        AnsiConsole.MarkupLine($"[green]Squashed {migrationFiles.Count} migrations -> 1 clean migration ({targetMigrationId}) {Emoji.Known.Sparkles}[/]");

        if (remainingMigrations > 1)
        {
            AnsiConsole.MarkupLine($"[dim]  Remaining migrations: {remainingMigrations - 1} (after target)[/]");
        }
        AnsiConsole.MarkupLine($"[dim]  Total migration files: {totalMigrationsOriginal} -> {totalAfter}[/]");

        if (classificationResult.Preserved.Count > 0 || classificationResult.Discarded.Count > 0)
        {
            AnsiConsole.MarkupLine("");
            AnsiConsole.MarkupLine("[dim]  SqlOperation analysis:[/]");
            AnsiConsole.MarkupLine($"[dim]{SqlOperationClassifier.GenerateSummary(classificationResult)}[/]");
        }

        AnsiConsole.MarkupLine("");
        AnsiConsole.MarkupLine($"[dim]  Fixup SQL: {fixupSql}[/]");
    }

    /// <summary>
    /// Finds the position of the closing brace of a named method in migration code.
    /// Returns the position just before the closing brace, suitable for inserting content.
    /// </summary>
    private static int FindMethodClosingBrace(string code, string methodName)
    {
        var signature = $"protected override void {methodName}(MigrationBuilder migrationBuilder)";
        var sigIndex = code.IndexOf(signature, StringComparison.Ordinal);
        if (sigIndex == -1)
            return -1;

        var braceCounter = new MigrationFileManager.BraceCounter();
        var depth = 0;
        var started = false;

        for (var i = sigIndex; i < code.Length; i++)
        {
            // Process line by line to use the BraceCounter correctly
            var lineEnd = code.IndexOf('\n', i);
            if (lineEnd == -1) lineEnd = code.Length;
            var line = code.Substring(i, lineEnd - i);

            var braceChange = braceCounter.CountBraces(line);

            if (!started && braceChange > 0)
            {
                started = true;
                depth += braceChange;
            }
            else if (started)
            {
                depth += braceChange;
                if (depth <= 0)
                {
                    // Find the actual closing brace position in this line
                    var lastBrace = line.LastIndexOf('}');
                    if (lastBrace >= 0)
                        return i + lastBrace;
                    return i;
                }
            }

            i = lineEnd;
        }

        return -1;
    }

    private class AggregatedMethodResult
    {
        public string AggregatedContent { get; set; } = null!;
        public HashSet<string> UsingStatements { get; set; } = [];
    }

    private static AggregatedMethodResult GetAggregatedMethodContent(
        IEnumerable<string> files,
        string methodName,
        bool collectUsings = false)
    {
        var result = new AggregatedMethodResult();
        var aggregatedContent = new StringBuilder();

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var migrationLines = File.ReadAllLines(file);

            if (collectUsings)
            {
                var usings = ExtractUsingStatements(migrationLines);
                foreach (var u in usings)
                {
                    result.UsingStatements.Add(u);
                }
            }

            var methodContent = ExtractMethodContent(migrationLines, methodName);
            if (!string.IsNullOrEmpty(methodContent))
            {
                aggregatedContent.AppendLine("{");
                aggregatedContent.AppendLine($"// {fileName}");
                aggregatedContent.AppendLine(methodContent);
                aggregatedContent.AppendLine("}");
                aggregatedContent.AppendLine();
            }
        }

        result.AggregatedContent = aggregatedContent.ToString();
        return result;
    }

    private static string ExtractMethodContent(string[] lines, string methodName)
    {
        var methodSignature = $"protected override void {methodName}(MigrationBuilder migrationBuilder)";
        int methodStartIndex = -1;

        // Find the line index where the method starts
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(methodSignature))
            {
                methodStartIndex = i;
                break;
            }
        }

        if (methodStartIndex == -1)
        {
            // Method not found
            return string.Empty;
        }

        var methodContent = new StringBuilder();
        int braceLevel = 0;
        bool methodStarted = false;
        var braceCounter = new MigrationFileManager.BraceCounter();

        // Start from the method signature line
        for (int i = methodStartIndex; i < lines.Length; i++)
        {
            var line = lines[i];

            if (!methodStarted)
            {
                // Look for the opening brace
                if (line.Contains("{"))
                {
                    methodStarted = true;
                    braceLevel += braceCounter.CountBraces(line);

                    // Capture the content after the opening brace on the same line
                    int braceIndex = line.IndexOf('{');
                    if (braceIndex + 1 < line.Length)
                    {
                        var afterBrace = line.Substring(braceIndex + 1);
                        if (!string.IsNullOrWhiteSpace(afterBrace))
                        {
                            methodContent.AppendLine(afterBrace);
                        }
                    }
                }
            }
            else
            {
                braceLevel += braceCounter.CountBraces(line);

                if (braceLevel == 0)
                {
                    // End of method
                    break;
                }
                else
                {
                    methodContent.AppendLine(line);
                }
            }
        }

        return methodContent.ToString().Trim();
    }

    private static IEnumerable<string> ExtractUsingStatements(string[] lines)
    {
        return lines.Where(line => line.TrimStart().StartsWith("using ")).Select(line => line.Trim());
    }

    private static void UpdateUsingStatements(List<string> lines, HashSet<string> usingStatements)
    {
        var namespaceIndex = lines.FindIndex(line => line.TrimStart().StartsWith("namespace "));
        if (namespaceIndex == -1)
        {
            AnsiConsole.MarkupLine("[red]No namespace declaration found in the file.[/]");
            return;
        }

        var namespaceLine = lines[namespaceIndex];
        var isScopedNamespace = namespaceLine.TrimEnd().EndsWith(";");
        var insertIndex = isScopedNamespace ? namespaceIndex + 1 : namespaceIndex + 2;

        // Remove any existing using statements immediately after the namespace declaration
        while (insertIndex < lines.Count && lines[insertIndex].TrimStart().StartsWith("using "))
        {
            lines.RemoveAt(insertIndex);
        }

        // Sort and prepare the usings
        var sortedUsings = usingStatements.OrderBy(u => u).ToList();
        if (isScopedNamespace)
        {
            // Insert an empty line after the namespace for readability in scoped namespaces
            sortedUsings.Insert(0, "");
            sortedUsings.Add(Environment.NewLine);
            lines.InsertRange(insertIndex, sortedUsings);
            return;
        }

        var indentation = MigrationFileManager.GetIndentation(lines[namespaceIndex]) + "    ";
        var indentedUsings = sortedUsings.Select(u => !string.IsNullOrEmpty(u) ? indentation + u : u).ToList();
        indentedUsings.Add(Environment.NewLine);
        lines.InsertRange(insertIndex, indentedUsings);
    }

    private static void UpdateDesignerFile(string designerFilePath, string firstMigrationFilePath)
    {
        var designerContent = File.ReadAllText(designerFilePath);
        var firstMigrationFileName = Path.GetFileNameWithoutExtension(firstMigrationFilePath);

        // Extract class name from migration filename
        // Format: YYYYMMDDHHMMSS_MigrationName
        // Extract everything after the 14-digit timestamp and underscore
        var className = MigrationFileManager.ExtractMigrationClassName(firstMigrationFileName);

        // Replace the Migration attribute (allow optional whitespace)
        designerContent = Regex.Replace(designerContent, @"\[Migration\(\s*""[^""]*""\s*\)\]", $"[Migration(\"{firstMigrationFileName}\")]");

        // Replace the class name - need to handle names with underscores
        designerContent = Regex.Replace(designerContent, @"partial class [\w_]+", $"partial class {className}");


        File.WriteAllText(designerFilePath, designerContent);
    }

    /// <summary>
    /// Detects problematic rename operations where a renamed entity is subsequently dropped.
    /// This pattern causes issues in squashed migrations because the drop references an entity
    /// by its new name, but in a fresh database context, the rename history doesn't exist.
    /// </summary>
    internal static bool HasProblematicRenameOperations(IEnumerable<string> migrationFiles)
    {
        foreach (var file in migrationFiles)
        {
            // Skip Designer files
            if (file.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var content = File.ReadAllText(file);

            if (HasRenamedEntitySubsequentlyDropped(content))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Checks if any renamed entity (column, table, or index) is subsequently dropped.
    /// </summary>
    private static bool HasRenamedEntitySubsequentlyDropped(string content)
    {
        // Check columns: RenameColumn followed by DropColumn for the same table.newName
        var renamedColumns = FindRenamedColumns(content);
        var droppedColumns = FindDroppedColumns(content);

        foreach (var (table, newName, renamePos) in renamedColumns)
        {
            if (droppedColumns.Any(d =>
                d.position > renamePos &&
                string.Equals(d.table, table, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // Check tables: RenameTable followed by DropTable for the same newName
        var renamedTables = FindRenamedTables(content);
        var droppedTables = FindDroppedTables(content);

        foreach (var (newName, renamePos) in renamedTables)
        {
            if (droppedTables.Any(d =>
                d.position > renamePos &&
                string.Equals(d.name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // Check indexes: RenameIndex followed by DropIndex for the same newName
        var renamedIndexes = FindRenamedIndexes(content);
        var droppedIndexes = FindDroppedIndexes(content);

        foreach (var (newName, renamePos) in renamedIndexes)
        {
            if (droppedIndexes.Any(d =>
                d.position > renamePos &&
                string.Equals(d.name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds all RenameColumn operations and extracts (table, newName, position).
    /// </summary>
    private static List<(string table, string newName, int position)> FindRenamedColumns(string content)
    {
        var results = new List<(string table, string newName, int position)>();
        var pattern = @"\.RenameColumn\s*\(([\s\S]*?)\);";

        foreach (Match match in Regex.Matches(content, pattern))
        {
            var args = match.Groups[1].Value;
            var newNameMatch = Regex.Match(args, @"newName:\s*""([^""]+)""");
            var tableMatch = Regex.Match(args, @"table:\s*""([^""]+)""");

            if (newNameMatch.Success && tableMatch.Success)
            {
                results.Add((tableMatch.Groups[1].Value, newNameMatch.Groups[1].Value, match.Index));
            }
        }

        return results;
    }

    /// <summary>
    /// Finds all DropColumn operations and extracts (table, name, position).
    /// </summary>
    private static List<(string table, string name, int position)> FindDroppedColumns(string content)
    {
        var results = new List<(string table, string name, int position)>();
        var pattern = @"\.DropColumn\s*\(([\s\S]*?)\);";

        foreach (Match match in Regex.Matches(content, pattern))
        {
            var args = match.Groups[1].Value;
            var nameMatch = Regex.Match(args, @"name:\s*""([^""]+)""");
            var tableMatch = Regex.Match(args, @"table:\s*""([^""]+)""");

            if (nameMatch.Success && tableMatch.Success)
            {
                results.Add((tableMatch.Groups[1].Value, nameMatch.Groups[1].Value, match.Index));
            }
        }

        return results;
    }

    /// <summary>
    /// Finds all RenameTable operations and extracts (newName, position).
    /// </summary>
    private static List<(string newName, int position)> FindRenamedTables(string content)
    {
        var results = new List<(string newName, int position)>();
        var pattern = @"\.RenameTable\s*\(([\s\S]*?)\);";

        foreach (Match match in Regex.Matches(content, pattern))
        {
            var args = match.Groups[1].Value;
            var newNameMatch = Regex.Match(args, @"newName:\s*""([^""]+)""");

            if (newNameMatch.Success)
            {
                results.Add((newNameMatch.Groups[1].Value, match.Index));
            }
        }

        return results;
    }

    /// <summary>
    /// Finds all DropTable operations and extracts (name, position).
    /// </summary>
    private static List<(string name, int position)> FindDroppedTables(string content)
    {
        var results = new List<(string name, int position)>();
        var pattern = @"\.DropTable\s*\(([\s\S]*?)\);";

        foreach (Match match in Regex.Matches(content, pattern))
        {
            var args = match.Groups[1].Value;
            var nameMatch = Regex.Match(args, @"name:\s*""([^""]+)""");

            if (nameMatch.Success)
            {
                results.Add((nameMatch.Groups[1].Value, match.Index));
            }
        }

        return results;
    }

    /// <summary>
    /// Finds all RenameIndex operations and extracts (newName, position).
    /// </summary>
    private static List<(string newName, int position)> FindRenamedIndexes(string content)
    {
        var results = new List<(string newName, int position)>();
        var pattern = @"\.RenameIndex\s*\(([\s\S]*?)\);";

        foreach (Match match in Regex.Matches(content, pattern))
        {
            var args = match.Groups[1].Value;
            var newNameMatch = Regex.Match(args, @"newName:\s*""([^""]+)""");

            if (newNameMatch.Success)
            {
                results.Add((newNameMatch.Groups[1].Value, match.Index));
            }
        }

        return results;
    }

    /// <summary>
    /// Finds all DropIndex operations and extracts (name, position).
    /// </summary>
    private static List<(string name, int position)> FindDroppedIndexes(string content)
    {
        var results = new List<(string name, int position)>();
        var pattern = @"\.DropIndex\s*\(([\s\S]*?)\);";

        foreach (Match match in Regex.Matches(content, pattern))
        {
            var args = match.Groups[1].Value;
            var nameMatch = Regex.Match(args, @"name:\s*""([^""]+)""");

            if (nameMatch.Success)
            {
                results.Add((nameMatch.Groups[1].Value, match.Index));
            }
        }

        return results;
    }

    private static void ReplaceWithSqlScript(string migrationFilePath, string upSql, string downSql)
    {
        var lines = File.ReadAllLines(migrationFilePath).ToList();

        // Sanitize SQL to remove statements that conflict with EF Core's runtime behavior
        upSql = MigrationFileManager.SanitizeEfGeneratedSql(upSql);
        downSql = MigrationFileManager.SanitizeEfGeneratedSql(downSql);

        // Find the Up method and replace it
        var upMethodSignature = "protected override void Up(MigrationBuilder migrationBuilder)";
        var upMethodIndex = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Contains(upMethodSignature))
            {
                upMethodIndex = i;
                break;
            }
        }

        if (upMethodIndex != -1)
        {
            var upSqlContent = $@"        migrationBuilder.Sql(@""
{upSql.Replace("\"", "\"\"")}        "");";

            MigrationFileManager.ReplaceMethodContent(lines, "Up", upSqlContent);
        }

        // Find the Down method and replace it
        var downSqlContent = $@"        migrationBuilder.Sql(@""
{downSql.Replace("\"", "\"\"")}        "");";

        MigrationFileManager.ReplaceMethodContent(lines, "Down", downSqlContent);

        File.WriteAllLines(migrationFilePath, lines);
    }
}
