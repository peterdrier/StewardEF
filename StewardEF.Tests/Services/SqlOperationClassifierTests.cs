namespace StewardEF.Tests.Services;

using Shouldly;
using StewardEF.Services;

public class SqlOperationClassifierTests
{
    [Fact]
    public void ExtractTrackedTables_ShouldFindTableNames()
    {
        var snapshot = @"
            modelBuilder.Entity(""MyApp.Models.User"", b =>
            {
                b.ToTable(""Users"");
            });
            modelBuilder.Entity(""MyApp.Models.Order"", b =>
            {
                b.ToTable(""Orders"", ""dbo"");
            });
        ";

        var tables = SqlOperationClassifier.ExtractTrackedTables(snapshot);

        tables.ShouldContain("Users");
        tables.ShouldContain("Orders");
        tables.Count.ShouldBe(2);
    }

    [Fact]
    public void ClassifySql_CreateFunction_ShouldBeDdlOnUntracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "CREATE FUNCTION my_function() RETURNS void AS $$ BEGIN END; $$ LANGUAGE plpgsql;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
    }

    [Fact]
    public void ClassifySql_CreateOrReplaceFunction_ShouldBeDdlOnUntracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "CREATE OR REPLACE FUNCTION my_function() RETURNS void AS $$ BEGIN END; $$ LANGUAGE plpgsql;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
    }

    [Fact]
    public void ClassifySql_CreateTrigger_ShouldBeDdlOnUntracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "CREATE TRIGGER trg_audit AFTER INSERT ON Users FOR EACH ROW EXECUTE FUNCTION audit_fn();";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
    }

    [Fact]
    public void ClassifySql_CreateExtension_ShouldBeDdlOnUntracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "CREATE EXTENSION IF NOT EXISTS \"uuid-ossp\";";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
    }

    [Fact]
    public void ClassifySql_DropFunction_ShouldBeDdlOnUntracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "DROP FUNCTION IF EXISTS my_function();";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
    }

    [Fact]
    public void ClassifySql_CreateView_ShouldBeDdlOnUntracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "CREATE VIEW user_summary AS SELECT id, email FROM Users;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
    }

    [Fact]
    public void ClassifySql_UpdateOnTrackedTable_ShouldBeDml()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "UPDATE Users SET Email = LOWER(Email) WHERE Email != LOWER(Email);";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DmlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_InsertIntoTrackedTable_ShouldBeDml()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "INSERT INTO Users (Id, Email) VALUES ('1', 'test@test.com');";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DmlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_DeleteFromTrackedTable_ShouldBeDml()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "DELETE FROM Users WHERE IsDeleted = true;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DmlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_UpdateOnUntrackedTable_ShouldBeUnknown()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "UPDATE AuditLog SET Processed = true;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        // DML on untracked table — unknown, preserve it
        result.ShouldBe(SqlOperationClassifier.SqlClassification.Unknown);
    }

    [Fact]
    public void ClassifySql_CreateTableOnTracked_ShouldBeDdlOnTracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "CREATE TABLE Users (Id text PRIMARY KEY, Email text);";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_AlterTableOnTracked_ShouldBeDdlOnTracked()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "ALTER TABLE Users ADD COLUMN Phone text;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_DropTableOnUntracked_ShouldBeUnknown()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "DROP TABLE IF EXISTS TempData;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        // DROP TABLE on untracked — unknown, preserve it
        result.ShouldBe(SqlOperationClassifier.SqlClassification.Unknown);
    }

    [Fact]
    public void ClassifySql_SchemaQualifiedTable_ShouldMatchCorrectly()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "INSERT INTO dbo.Users (Id) VALUES ('1');";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DmlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_QuotedTableName_ShouldMatchCorrectly()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "UPDATE \"Users\" SET Email = LOWER(Email);";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.DmlOnTrackedTable);
    }

    [Fact]
    public void ClassifySql_UnrecognizedStatement_ShouldBeUnknown()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Users" };
        var sql = "GRANT SELECT ON Users TO readonly_role;";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        result.ShouldBe(SqlOperationClassifier.SqlClassification.Unknown);
    }

    [Fact]
    public void ClassifySql_EmptyTrackedTables_DmlShouldBeUnknown()
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sql = "UPDATE Users SET Email = LOWER(Email);";

        var result = SqlOperationClassifier.ClassifySql(sql, tables);

        // No tracked tables known — can't classify, preserve it
        result.ShouldBe(SqlOperationClassifier.SqlClassification.Unknown);
    }

    [Fact]
    public void ExtractSqlCalls_ShouldFindVerbatimStringCalls()
    {
        var content = @"
using Microsoft.EntityFrameworkCore.Migrations;

namespace MyApp.Migrations
{
    public partial class AddTrigger : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@""CREATE FUNCTION my_func() RETURNS void AS $$ BEGIN END; $$ LANGUAGE plpgsql;"");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}";

        var calls = SqlOperationClassifier.ExtractSqlCalls(content, "Up");

        calls.Count.ShouldBe(1);
        calls[0].sqlText.ShouldContain("CREATE FUNCTION");
    }

    [Fact]
    public void ExtractSqlCalls_ShouldFindRegularStringCalls()
    {
        var content = @"
using Microsoft.EntityFrameworkCore.Migrations;

namespace MyApp.Migrations
{
    public partial class AddTrigger : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""CREATE EXTENSION IF NOT EXISTS \""uuid-ossp\"";"");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}";

        var calls = SqlOperationClassifier.ExtractSqlCalls(content, "Up");

        calls.Count.ShouldBe(1);
        calls[0].sqlText.ShouldContain("CREATE EXTENSION");
    }

    [Fact]
    public void ExtractSqlCalls_ShouldReturnEmptyForNoSqlCalls()
    {
        var content = @"
using Microsoft.EntityFrameworkCore.Migrations;

namespace MyApp.Migrations
{
    public partial class AddColumn : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: ""Email"", table: ""Users"");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: ""Email"", table: ""Users"");
        }
    }
}";

        var calls = SqlOperationClassifier.ExtractSqlCalls(content, "Up");

        calls.Count.ShouldBe(0);
    }

    [Fact]
    public void ClassifyMigrationSqlOperations_ShouldPreserveFunctionAndDiscardDml()
    {
        var sources = new Dictionary<string, string>
        {
            ["Migration1.cs"] = @"
using Microsoft.EntityFrameworkCore.Migrations;
namespace MyApp.Migrations
{
    public partial class Migration1 : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@""CREATE FUNCTION audit_fn() RETURNS trigger AS $$ BEGIN RETURN NEW; END; $$ LANGUAGE plpgsql;"");
            migrationBuilder.Sql(@""UPDATE Users SET Email = LOWER(Email);"");
        }
        protected override void Down(MigrationBuilder migrationBuilder) { }
    }
}"
        };

        var snapshot = @"b.ToTable(""Users"");";

        var result = SqlOperationClassifier.ClassifyMigrationSqlOperations(sources, snapshot);

        result.Preserved.Count.ShouldBe(1);
        result.Preserved[0].Classification.ShouldBe(SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject);
        result.Preserved[0].SqlText.ShouldContain("CREATE FUNCTION");

        result.Discarded.Count.ShouldBe(1);
        result.Discarded[0].Classification.ShouldBe(SqlOperationClassifier.SqlClassification.DmlOnTrackedTable);
    }

    [Fact]
    public void GenerateSummary_ShouldFormatCorrectly()
    {
        var result = new SqlOperationClassifier.ClassificationResult
        {
            Preserved =
            {
                new SqlOperationClassifier.ClassifiedSqlOperation
                {
                    SqlText = "CREATE FUNCTION",
                    MigrationBuilderCall = "migrationBuilder.Sql(...)",
                    Classification = SqlOperationClassifier.SqlClassification.DdlOnUntrackedObject,
                    SourceFile = "Migration1.cs"
                }
            },
            Discarded =
            {
                new SqlOperationClassifier.ClassifiedSqlOperation
                {
                    SqlText = "UPDATE Users",
                    MigrationBuilderCall = "migrationBuilder.Sql(...)",
                    Classification = SqlOperationClassifier.SqlClassification.DmlOnTrackedTable,
                    SourceFile = "Migration2.cs"
                }
            }
        };

        var summary = SqlOperationClassifier.GenerateSummary(result);

        summary.ShouldContain("1 preserved");
        summary.ShouldContain("1 discarded");
        summary.ShouldContain("DDL on untracked");
        summary.ShouldContain("DML on tracked");
    }
}
