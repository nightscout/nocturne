using System.Security.Cryptography;
using System.Text;
using Nocturne.Infrastructure.Data.Migrations;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// <c>MergeTandemExerciseCopies</c> shipped and may already have run, and <c>MergeTandemExercisesHeldByAnotherWriter</c>
/// is built from its pieces, so the SQL it runs stays the SQL that shipped.
/// </summary>
[Trait("Category", "Unit")]
public class MergeTandemExerciseCopiesSqlTests
{
    [Fact]
    public void The_merge_runs_the_sql_that_shipped()
    {
        var sql = MergeTandemExerciseCopies.MergeSql.ReplaceLineEndings("\n");

        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)))
            .Should().Be("a42fd8ebfc8e6548abd05c97ff93f5bff5a25f7847e25be778e089b99434c909");
    }
}
