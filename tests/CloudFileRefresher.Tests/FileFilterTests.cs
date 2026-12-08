using CloudFileRefresher.Core.Scanning;

namespace CloudFileRefresher.Tests;

public class FileFilterTests
{
    [Theory]
    [InlineData("Model.0001.rvt", true)]
    [InlineData("Family.0123.RFA", true)]
    [InlineData("Template.0002.rte", true)]
    [InlineData("Model.rvt", false)]
    [InlineData("Model.001.rvt", false)]
    [InlineData("Model 0001.rvt", false)]
    [InlineData("Notes.0001.txt", false)]
    public void RecognisesRevitBackups(string name, bool isBackup) =>
        Assert.Equal(isBackup, FileFilter.IsRevitBackup(name));

    [Theory]
    [InlineData("rvt; .RFA, *.rte", new[] { ".rvt", ".rfa", ".rte" })]
    [InlineData(".rvt .rvt", new[] { ".rvt" })]
    [InlineData("*", new string[0])]
    [InlineData("*.*", new string[0])]
    [InlineData("", new string[0])]
    public void ParsesFileTypes(string text, string[] expected) =>
        Assert.Equal(expected, FileFilter.ParseExtensions(text));

    [Fact]
    public void DefaultRevitSearch()
    {
        var filter = new FileFilter(".rvt", "", "", "", excludeRevitBackups: true);

        Assert.Equal(FilterDecision.Include, filter.Evaluate("Tower.rvt"));
        Assert.Equal(FilterDecision.Include, filter.Evaluate("TOWER.RVT"));
        Assert.Equal(FilterDecision.RevitBackup, filter.Evaluate("Tower.0003.rvt"));
        Assert.Equal(FilterDecision.WrongType, filter.Evaluate("Door.rfa"));
        Assert.Equal(FilterDecision.WrongType, filter.Evaluate("Tower.rvt.bak"));
    }

    [Fact]
    public void BackupsIncludedWhenOptionIsOff()
    {
        var filter = new FileFilter(".rvt", "", "", "", excludeRevitBackups: false);
        Assert.Equal(FilterDecision.Include, filter.Evaluate("Tower.0003.rvt"));
    }

    [Fact]
    public void AnyTypeWhenTypesAreEmpty()
    {
        var filter = new FileFilter("*", "", "", "", excludeRevitBackups: true);
        Assert.Equal(FilterDecision.Include, filter.Evaluate("Report.pdf"));
        Assert.Equal(FilterDecision.RevitBackup, filter.Evaluate("Tower.0003.rvt"));
    }

    [Fact]
    public void NameTerms_ContainsOrWildcard()
    {
        var filter = new FileFilter(".rvt", "tower; Site*", "", "", excludeRevitBackups: true);

        Assert.Equal(FilterDecision.Include, filter.Evaluate("North Tower_ARCH.rvt"));
        Assert.Equal(FilterDecision.Include, filter.Evaluate("Site Plan.rvt"));
        Assert.Equal(FilterDecision.NameNotMatched, filter.Evaluate("My Site Plan.rvt"));
        Assert.Equal(FilterDecision.NameNotMatched, filter.Evaluate("Podium.rvt"));
    }

    [Theory]
    [InlineData("*Tower", "North Tower.rvt", true)]
    [InlineData("*Tower", "North Tower B.rvt", false)]
    [InlineData("*.rfa", "Door.rfa", true)]
    [InlineData("*.rfa", "Door.rvt", false)]
    [InlineData("Tower?", "TowerA.rvt", true)]
    [InlineData("_detached", "Model_detached.rvt", true)]
    public void NameTermMatching(string term, string name, bool expected) =>
        Assert.Equal(expected, FileFilter.NameTermMatches(term, name));

    [Fact]
    public void ExcludedNamesWinOverNameTerms()
    {
        var filter = new FileFilter(".rvt", "Tower", "_detached; *_OLD*", "", excludeRevitBackups: true);

        Assert.Equal(FilterDecision.ExcludedName, filter.Evaluate("Tower_detached.rvt"));
        Assert.Equal(FilterDecision.ExcludedName, filter.Evaluate("Tower_OLD_v2.rvt"));
        Assert.Equal(FilterDecision.Include, filter.Evaluate("Tower.rvt"));
    }

    [Theory]
    [InlineData("Model_backup", false)]
    [InlineData("MODEL_BACKUP", false)]
    [InlineData("Revit_temp", false)]
    [InlineData("revit_TEMP", false)]
    [InlineData("Revit_temp2", true)]
    [InlineData("Project Files", true)]
    public void ExcludedFolders(string folder, bool searched)
    {
        var filter = new FileFilter(".rvt", "", "", "*_backup; Revit_temp", excludeRevitBackups: true);
        Assert.Equal(searched, filter.ShouldSearchFolder(folder));
    }
}
