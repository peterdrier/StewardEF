namespace StewardEF.Tests.Services;

using Shouldly;
using StewardEF.Services;

public class DesignTimeHelperTests
{
    [Fact]
    public void ExtractTargetFramework_SingleTarget_ShouldExtract()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
</Project>";

        var result = DesignTimeHelper.ExtractTargetFramework(csproj);

        result.ShouldBe("net8.0");
    }

    [Fact]
    public void ExtractTargetFramework_MultiTarget_ShouldReturnFirst()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFrameworks>net8.0;net9.0;net10.0</TargetFrameworks>
  </PropertyGroup>
</Project>";

        var result = DesignTimeHelper.ExtractTargetFramework(csproj);

        result.ShouldBe("net8.0");
    }

    [Fact]
    public void ExtractTargetFramework_Missing_ShouldReturnNull()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
</Project>";

        var result = DesignTimeHelper.ExtractTargetFramework(csproj);

        result.ShouldBeNull();
    }

    [Fact]
    public void ExtractEfCoreVersion_DirectReference_ShouldExtract()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <ItemGroup>
    <PackageReference Include=""Microsoft.EntityFrameworkCore"" Version=""8.0.4"" />
  </ItemGroup>
</Project>";

        var result = DesignTimeHelper.ExtractEfCoreVersion(csproj);

        result.ShouldBe("8.0.4");
    }

    [Fact]
    public void ExtractEfCoreVersion_NpgsqlProvider_ShouldExtract()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <ItemGroup>
    <PackageReference Include=""Npgsql.EntityFrameworkCore.PostgreSQL"" Version=""8.0.2"" />
  </ItemGroup>
</Project>";

        var result = DesignTimeHelper.ExtractEfCoreVersion(csproj);

        result.ShouldBe("8.0.2");
    }

    [Fact]
    public void ExtractEfCoreVersion_DesignPackage_ShouldExtract()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <ItemGroup>
    <PackageReference Include=""Microsoft.EntityFrameworkCore.Design"" Version=""9.0.1"" />
  </ItemGroup>
</Project>";

        var result = DesignTimeHelper.ExtractEfCoreVersion(csproj);

        result.ShouldBe("9.0.1");
    }

    [Fact]
    public void ExtractEfCoreVersion_NoEfReference_ShouldReturnNull()
    {
        var csproj = @"<Project Sdk=""Microsoft.NET.Sdk"">
  <ItemGroup>
    <PackageReference Include=""Newtonsoft.Json"" Version=""13.0.3"" />
  </ItemGroup>
</Project>";

        var result = DesignTimeHelper.ExtractEfCoreVersion(csproj);

        result.ShouldBeNull();
    }

    [Fact]
    public void ExtractDbContextType_ShouldExtractFullyQualified()
    {
        var designer = @"
namespace MyApp.Migrations
{
    [DbContext(typeof(MyApp.Data.ApplicationDbContext))]
    [Migration(""20231201120000_Initial"")]
    partial class Initial
    {
    }
}";

        var result = DesignTimeHelper.ExtractDbContextType(designer);

        result.ShouldBe("MyApp.Data.ApplicationDbContext");
    }

    [Fact]
    public void ExtractDbContextType_ShouldExtractUnqualified()
    {
        var designer = @"
using MyApp.Data;
namespace MyApp.Migrations
{
    [DbContext(typeof(ApplicationDbContext))]
    [Migration(""20231201120000_Initial"")]
    partial class Initial
    {
    }
}";

        var result = DesignTimeHelper.ExtractDbContextType(designer);

        result.ShouldBe("ApplicationDbContext");
    }

    [Fact]
    public void ExtractDbContextType_NotPresent_ShouldReturnNull()
    {
        var designer = @"
namespace MyApp.Migrations
{
    [Migration(""20231201120000_Initial"")]
    partial class Initial
    {
    }
}";

        var result = DesignTimeHelper.ExtractDbContextType(designer);

        result.ShouldBeNull();
    }

    [Fact]
    public void ExtractMigrationFullType_ShouldCombineNamespaceAndClass()
    {
        var designer = @"
namespace MyApp.Migrations
{
    [DbContext(typeof(ApplicationDbContext))]
    [Migration(""20231201120000_Initial"")]
    partial class Initial
    {
    }
}";

        var result = DesignTimeHelper.ExtractMigrationFullType(designer);

        result.ShouldBe("MyApp.Migrations.Initial");
    }

    [Fact]
    public void ExtractMigrationFullType_ScopedNamespace_ShouldWork()
    {
        var designer = @"
namespace MyApp.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration(""20231201120000_AddUserTable"")]
partial class AddUserTable
{
}";

        var result = DesignTimeHelper.ExtractMigrationFullType(designer);

        result.ShouldBe("MyApp.Migrations.AddUserTable");
    }

    [Fact]
    public void ExtractMigrationFullType_UnderscoresInClassName_ShouldWork()
    {
        var designer = @"
namespace MyApp.Migrations
{
    [Migration(""20231201120000_Add_User_Table"")]
    partial class Add_User_Table
    {
    }
}";

        var result = DesignTimeHelper.ExtractMigrationFullType(designer);

        result.ShouldBe("MyApp.Migrations.Add_User_Table");
    }
}
