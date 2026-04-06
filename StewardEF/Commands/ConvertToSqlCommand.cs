namespace StewardEF.Commands;

using Spectre.Console;
using Spectre.Console.Cli;
using StewardEF.Services;

internal class ConvertToSqlCommand : Command<ConvertToSqlCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "[MigrationsDirectory]")]
        public string? MigrationsDirectory { get; set; }

        [CommandOption("-p|--project")]
        public string? ProjectPath { get; set; }

        [CommandOption("-m|--migration")]
        public string? MigrationName { get; set; }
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

        ConvertMigrationToSql(directory, settings.ProjectPath, settings.MigrationName);
        return 0;
    }

    static void ConvertMigrationToSql(string directory, string? projectPath, string? migrationName)
    {
        // Find the project file
        var projectFile = MigrationFileManager.FindProjectFile(directory, projectPath);
        if (projectFile == null)
        {
            AnsiConsole.MarkupLine("[red]Could not find a .csproj file. Use --project to specify the path.[/]");
            return;
        }

        AnsiConsole.MarkupLine($"[dim]Using project: {Path.GetFileName(projectFile)}[/]");

        // Find the migration file to convert
        string? migrationFile;
        string? designerFile;

        if (!string.IsNullOrWhiteSpace(migrationName))
        {
            // Find specific migration by name
            var files = Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly);
            migrationFile = files.FirstOrDefault(f =>
                Path.GetFileName(f).Contains(migrationName, StringComparison.OrdinalIgnoreCase) &&
                !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) &&
                !f.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase));

            if (migrationFile == null)
            {
                AnsiConsole.MarkupLine($"[red]Could not find migration: {migrationName}[/]");
                return;
            }

            designerFile = migrationFile.Replace(".cs", ".Designer.cs");
        }
        else
        {
            // Find the most recent migration (excluding snapshot)
            var files = Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
                .Where(f => !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f)
                .ToList();

            if (files.Count == 0)
            {
                AnsiConsole.MarkupLine("[red]No migration files found in the directory.[/]");
                return;
            }

            migrationFile = files.First();
            designerFile = migrationFile.Replace(".cs", ".Designer.cs");
        }

        if (!File.Exists(designerFile))
        {
            AnsiConsole.MarkupLine($"[red]Designer file not found: {Path.GetFileName(designerFile)}[/]");
            return;
        }

        AnsiConsole.MarkupLine($"[yellow]Converting migration to SQL: {Path.GetFileName(migrationFile)}[/]");

        // Extract migration ID from designer file
        var migrationId = MigrationFileManager.ExtractMigrationId(designerFile);
        if (migrationId == null)
        {
            AnsiConsole.MarkupLine("[red]Could not extract migration ID from Designer file.[/]");
            return;
        }

        AnsiConsole.MarkupLine("[dim]Generating SQL scripts...[/]");

        // Generate SQL scripts
        var upSql = MigrationFileManager.ExecuteEfScript("0", migrationId, projectFile);
        if (upSql == null)
        {
            AnsiConsole.MarkupLine("[red]Failed to generate Up SQL script.[/]");
            return;
        }

        var downSql = MigrationFileManager.ExecuteEfScript(migrationId, "0", projectFile);
        if (downSql == null)
        {
            AnsiConsole.MarkupLine("[red]Failed to generate Down SQL script.[/]");
            return;
        }

        // Replace migration content with SQL
        ReplaceWithSqlScript(migrationFile, upSql, downSql);

        AnsiConsole.MarkupLine($"[green]Migration converted to SQL successfully! {Emoji.Known.Sparkles}[/]");
    }

    private static void ReplaceWithSqlScript(string migrationFilePath, string upSql, string downSql)
    {
        var lines = File.ReadAllLines(migrationFilePath).ToList();

        // Sanitize SQL to remove statements that conflict with EF Core's runtime behavior
        upSql = MigrationFileManager.SanitizeEfGeneratedSql(upSql);
        downSql = MigrationFileManager.SanitizeEfGeneratedSql(downSql);

        // Replace Up method with SQL
        var upSqlContent = $@"        migrationBuilder.Sql(@""
{upSql.Replace("\"", "\"\"")}        "");";

        MigrationFileManager.ReplaceMethodContent(lines, "Up", upSqlContent);

        // Replace Down method with SQL
        var downSqlContent = $@"        migrationBuilder.Sql(@""
{downSql.Replace("\"", "\"\"")}        "");";

        MigrationFileManager.ReplaceMethodContent(lines, "Down", downSqlContent);

        File.WriteAllLines(migrationFilePath, lines);
    }
}
