namespace PeopleFirstClient.Tests;

/// <summary>Every folder and file these tests make goes under the run's folder (TestTemp, linked from
/// background-tools-lib's tests/Shared), which is removed when the run ends.</summary>
public class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
}
