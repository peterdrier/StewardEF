namespace StewardEF.Services;

using System.Text.RegularExpressions;

internal static class SqlOperationClassifier
{
    internal enum SqlClassification
    {
        DdlOnUntrackedObject,   // Keep: CREATE FUNCTION, CREATE TRIGGER, CREATE EXTENSION, etc.
        DmlOnTrackedTable,      // Discard: INSERT/UPDATE/DELETE on model tables
        DdlOnTrackedTable,      // Discard: handled by model differ
        Unknown                 // Keep: err on the side of preservation
    }

    internal class ClassifiedSqlOperation
    {
        public required string SqlText { get; init; }
        public required string MigrationBuilderCall { get; init; }
        public required SqlClassification Classification { get; init; }
        public required string SourceFile { get; init; }
    }

    internal class ClassificationResult
    {
        public List<ClassifiedSqlOperation> Preserved { get; init; } = [];
        public List<ClassifiedSqlOperation> Discarded { get; init; } = [];
        /// <summary>
        /// Down() SQL operations corresponding to the preserved Up() operations.
        /// Extracted from the original migrations' Down() methods in reverse order.
        /// </summary>
        public List<ClassifiedSqlOperation> PreservedDown { get; init; } = [];
    }

    /// <summary>
    /// Scans migration source files for migrationBuilder.Sql() calls, classifies them,
    /// and returns preserved (DDL on untracked objects) vs discarded (DML on tracked tables).
    /// </summary>
    internal static ClassificationResult ClassifyMigrationSqlOperations(
        Dictionary<string, string> migrationSources,
        string? snapshotContent)
    {
        var trackedTables = snapshotContent != null
            ? ExtractTrackedTables(snapshotContent)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = new ClassificationResult();

        foreach (var (filePath, content) in migrationSources)
        {
            // Skip designer files
            if (filePath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var sqlCalls = ExtractSqlCalls(content, "Up");
            foreach (var (sqlText, fullCall) in sqlCalls)
            {
                var classification = ClassifySql(sqlText, trackedTables);
                var classified = new ClassifiedSqlOperation
                {
                    SqlText = sqlText,
                    MigrationBuilderCall = fullCall,
                    Classification = classification,
                    SourceFile = Path.GetFileName(filePath)
                };

                if (classification == SqlClassification.DdlOnUntrackedObject ||
                    classification == SqlClassification.Unknown)
                {
                    result.Preserved.Add(classified);
                }
                else
                {
                    result.Discarded.Add(classified);
                }
            }

            // Also extract Down() SQL for preserved operations (rollback logic)
            var downSqlCalls = ExtractSqlCalls(content, "Down");
            foreach (var (sqlText, fullCall) in downSqlCalls)
            {
                var classification = ClassifySql(sqlText, trackedTables);
                if (classification == SqlClassification.DdlOnUntrackedObject ||
                    classification == SqlClassification.Unknown)
                {
                    result.PreservedDown.Add(new ClassifiedSqlOperation
                    {
                        SqlText = sqlText,
                        MigrationBuilderCall = fullCall,
                        Classification = classification,
                        SourceFile = Path.GetFileName(filePath)
                    });
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Extracts all migrationBuilder.Sql(...) calls from the specified method in a migration file.
    /// Returns tuples of (extracted SQL text, full migrationBuilder.Sql() call).
    /// </summary>
    internal static List<(string sqlText, string fullCall)> ExtractSqlCalls(string content, string methodName)
    {
        var results = new List<(string sqlText, string fullCall)>();

        // Find the method body
        var methodBody = ExtractMethodBody(content, methodName);
        if (methodBody == null)
            return results;

        // Find all migrationBuilder.Sql( calls
        var pattern = @"migrationBuilder\.Sql\s*\(";
        foreach (Match match in Regex.Matches(methodBody, pattern))
        {
            var startIndex = match.Index;
            var callEnd = FindMatchingParenthesis(methodBody, match.Index + match.Length - 1);
            if (callEnd == -1)
                continue;

            // Include the semicolon if present
            var endIndex = callEnd;
            if (endIndex + 1 < methodBody.Length && methodBody[endIndex + 1] == ';')
                endIndex++;

            var fullCall = methodBody.Substring(startIndex, endIndex - startIndex + 1).Trim();

            // Extract the SQL string argument
            var argStart = match.Index + match.Length;
            var argContent = methodBody.Substring(argStart, callEnd - argStart).Trim();
            var sqlText = ExtractStringLiteral(argContent);

            if (sqlText != null)
            {
                results.Add((sqlText, fullCall));
            }
        }

        return results;
    }

    /// <summary>
    /// Extracts table names from a ModelSnapshot.cs file content.
    /// Looks for .ToTable("TableName") patterns.
    /// </summary>
    internal static HashSet<string> ExtractTrackedTables(string snapshotContent)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Match .ToTable("TableName") and .ToTable("TableName", "Schema")
        var pattern = @"\.ToTable\(\s*""([^""]+)""";
        foreach (Match match in Regex.Matches(snapshotContent, pattern))
        {
            tables.Add(match.Groups[1].Value);
        }

        return tables;
    }

    /// <summary>
    /// Classifies a SQL statement as DDL on untracked objects, DML on tracked tables, etc.
    /// </summary>
    internal static SqlClassification ClassifySql(string sql, HashSet<string> trackedTables)
    {
        var trimmed = sql.TrimStart();

        // DDL patterns for objects the model differ can't capture
        if (IsDdlOnUntrackedObjectType(trimmed))
            return SqlClassification.DdlOnUntrackedObject;

        // DML patterns on tracked tables
        if (IsDmlOnTrackedTable(trimmed, trackedTables))
            return SqlClassification.DmlOnTrackedTable;

        // DDL on tracked tables (CREATE TABLE, ALTER TABLE on model tables)
        if (IsDdlOnTrackedTable(trimmed, trackedTables))
            return SqlClassification.DdlOnTrackedTable;

        // Unknown — preserve by default
        return SqlClassification.Unknown;
    }

    /// <summary>
    /// Checks if the SQL is DDL on object types that the model differ can't generate:
    /// FUNCTION, PROCEDURE, TRIGGER, VIEW, EXTENSION, TYPE, SEQUENCE, SCHEMA, AGGREGATE
    /// </summary>
    private static bool IsDdlOnUntrackedObjectType(string sql)
    {
        var untrackedDdlPattern = @"^(CREATE(\s+OR\s+REPLACE)?|ALTER|DROP)\s+" +
                                  @"(FUNCTION|PROCEDURE|TRIGGER|VIEW|EXTENSION|TYPE|SEQUENCE|SCHEMA|AGGREGATE|RULE|POLICY|DOMAIN|OPERATOR|CAST|COLLATION|CONVERSION|EVENT\s+TRIGGER)";
        return Regex.IsMatch(sql, untrackedDdlPattern, RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Checks if the SQL is DML (INSERT/UPDATE/DELETE/MERGE) targeting a model-tracked table.
    /// </summary>
    private static bool IsDmlOnTrackedTable(string sql, HashSet<string> trackedTables)
    {
        if (trackedTables.Count == 0)
            return false;

        // Match INSERT INTO, UPDATE, DELETE FROM, MERGE INTO
        var dmlPatterns = new[]
        {
            @"^INSERT\s+INTO\s+(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?",
            @"^UPDATE\s+(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?",
            @"^DELETE\s+FROM\s+(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?",
            @"^MERGE\s+INTO\s+(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?"
        };

        foreach (var pattern in dmlPatterns)
        {
            var match = Regex.Match(sql, pattern, RegexOptions.IgnoreCase);
            if (match.Success && trackedTables.Contains(match.Groups[1].Value))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Checks if the SQL is DDL targeting a model-tracked table.
    /// </summary>
    private static bool IsDdlOnTrackedTable(string sql, HashSet<string> trackedTables)
    {
        if (trackedTables.Count == 0)
            return false;

        var ddlPatterns = new[]
        {
            @"^CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?",
            @"^ALTER\s+TABLE\s+(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?",
            @"^DROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:[\[\]""'`]?\w+[\[\]""'`]?\.)?[\[\]""'`]?(\w+)[\[\]""'`]?"
        };

        foreach (var pattern in ddlPatterns)
        {
            var match = Regex.Match(sql, pattern, RegexOptions.IgnoreCase);
            if (match.Success && trackedTables.Contains(match.Groups[1].Value))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts the body of a named method (Up/Down) from migration source text.
    /// </summary>
    private static string? ExtractMethodBody(string content, string methodName)
    {
        var signature = $"protected override void {methodName}(MigrationBuilder migrationBuilder)";
        var sigIndex = content.IndexOf(signature, StringComparison.Ordinal);
        if (sigIndex == -1)
            return null;

        // Find the opening brace
        var braceIndex = content.IndexOf('{', sigIndex + signature.Length);
        if (braceIndex == -1)
            return null;

        // Use BraceCounter to find matching close
        var braceCounter = new MigrationFileManager.BraceCounter();
        var depth = 0;
        var lines = content.Substring(braceIndex).Split('\n');
        var bodyBuilder = new System.Text.StringBuilder();
        var started = false;

        foreach (var line in lines)
        {
            depth += braceCounter.CountBraces(line);
            if (!started)
            {
                started = true;
                // Skip the opening brace line content before it
                var afterBrace = line.IndexOf('{');
                if (afterBrace >= 0 && afterBrace + 1 < line.Length)
                    bodyBuilder.AppendLine(line.Substring(afterBrace + 1));
            }
            else if (depth <= 0)
            {
                break;
            }
            else
            {
                bodyBuilder.AppendLine(line);
            }
        }

        return bodyBuilder.ToString();
    }

    /// <summary>
    /// Finds the matching closing parenthesis for an opening one at the given index.
    /// Respects strings and comments.
    /// </summary>
    private static int FindMatchingParenthesis(string text, int openIndex)
    {
        var depth = 1;
        var inString = false;
        var inVerbatimString = false;
        var inChar = false;

        for (var i = openIndex + 1; i < text.Length; i++)
        {
            var c = text[i];
            var prev = i > 0 ? text[i - 1] : '\0';
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inVerbatimString)
            {
                if (c == '"')
                {
                    if (next == '"')
                    {
                        i++; // Skip escaped quote
                        continue;
                    }
                    inVerbatimString = false;
                }
                continue;
            }

            if (inString)
            {
                if (c == '"' && prev != '\\')
                    inString = false;
                continue;
            }

            if (inChar)
            {
                if (c == '\'' && prev != '\\')
                    inChar = false;
                continue;
            }

            if (c == '@' && next == '"')
            {
                inVerbatimString = true;
                i++;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == '\'')
            {
                inChar = true;
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Extracts the string value from a C# string literal (regular or verbatim).
    /// </summary>
    private static string? ExtractStringLiteral(string argument)
    {
        var trimmed = argument.Trim();

        // Remove trailing parameters after the SQL string (e.g., ", suppressTransaction: true")
        // by finding the end of the first string argument

        if (trimmed.StartsWith("@\""))
        {
            // Verbatim string: @"..." — find the closing quote (not escaped "")
            var content = trimmed.Substring(2);
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        return sb.ToString();
                    }
                }
                else
                {
                    sb.Append(content[i]);
                }
            }
        }
        else if (trimmed.StartsWith("\""))
        {
            // Regular string: "..." — find the closing unescaped quote
            var content = trimmed.Substring(1);
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] == '\\' && i + 1 < content.Length)
                {
                    sb.Append(content[i + 1] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '\\' => '\\',
                        '"' => '"',
                        _ => content[i + 1]
                    });
                    i++;
                }
                else if (content[i] == '"')
                {
                    return sb.ToString();
                }
                else
                {
                    sb.Append(content[i]);
                }
            }
        }
        else if (trimmed.StartsWith("$\"") || trimmed.StartsWith("$@\"") || trimmed.StartsWith("@$\""))
        {
            // Interpolated strings — extract as-is without resolving interpolation
            // Best effort: return the raw content
            var start = trimmed.IndexOf('"') + 1;
            var end = trimmed.LastIndexOf('"');
            if (start > 0 && end > start)
                return trimmed.Substring(start, end - start);
        }

        return null;
    }

    /// <summary>
    /// Generates a summary of the classification results for display.
    /// </summary>
    internal static string GenerateSummary(ClassificationResult result)
    {
        var preserved = result.Preserved;
        var discarded = result.Discarded;

        if (preserved.Count == 0 && discarded.Count == 0)
            return "  No migrationBuilder.Sql() operations found";

        var sb = new System.Text.StringBuilder();

        if (preserved.Count > 0)
        {
            var ddlCount = preserved.Count(p => p.Classification == SqlClassification.DdlOnUntrackedObject);
            var unknownCount = preserved.Count(p => p.Classification == SqlClassification.Unknown);
            var parts = new List<string>();
            if (ddlCount > 0) parts.Add($"{ddlCount} DDL on untracked objects");
            if (unknownCount > 0) parts.Add($"{unknownCount} unclassified (preserved)");
            sb.AppendLine($"    {preserved.Count} preserved ({string.Join(", ", parts)})");
        }

        if (discarded.Count > 0)
        {
            var dmlCount = discarded.Count(d => d.Classification == SqlClassification.DmlOnTrackedTable);
            var ddlTrackedCount = discarded.Count(d => d.Classification == SqlClassification.DdlOnTrackedTable);
            var parts = new List<string>();
            if (dmlCount > 0) parts.Add($"{dmlCount} DML on tracked tables");
            if (ddlTrackedCount > 0) parts.Add($"{ddlTrackedCount} DDL on tracked tables");
            sb.AppendLine($"    {discarded.Count} discarded ({string.Join(", ", parts)})");
        }

        return sb.ToString().TrimEnd();
    }
}
