using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Job id -> abbreviation mapping behind GET /job (read by the app's job-change automations).
/// Pins the row ids the app's job glyphs rely on.
/// </summary>
public class JobsTests
{
    [Theory]
    [InlineData(1u, "GLA")]
    [InlineData(19u, "PLD")]
    [InlineData(21u, "WAR")]
    [InlineData(24u, "WHM")]
    [InlineData(30u, "NIN")]
    [InlineData(32u, "DRK")]
    [InlineData(35u, "RDM")]
    [InlineData(39u, "RPR")]
    [InlineData(40u, "SGE")]
    [InlineData(42u, "PCT")]
    public void Known_job_ids_map_to_their_abbreviation(uint id, string expected)
    {
        Assert.Equal(expected, Jobs.Abbreviation(id));
    }

    [Fact]
    public void Unknown_job_id_falls_back_to_JOBn()
    {
        Assert.Equal("JOB999", Jobs.Abbreviation(999));
        Assert.Equal("JOB0", Jobs.Abbreviation(0));
    }

    [Fact]
    public void Every_grand_company_through_dawntrail_job_is_known()
    {
        // 1..42 covers ARR..Dawntrail; the map is dense so no id should fall through.
        for (uint id = 1; id <= 42; id++)
        {
            Assert.False(Jobs.Abbreviation(id).StartsWith("JOB"), $"job {id} should be mapped");
        }
    }
}
