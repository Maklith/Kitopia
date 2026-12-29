using System.Security.Cryptography;
using System.Text;
using Kitopia.Desktop.Features.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class ScenarioDefinitionRecoveryTests
{
    private const string Original = """{"Name":"original"}""";
    private const string Submitted = """{"Name":"draft"}""";
    private const string External = "\uFEFF{ \"Name\": \"外部修改\" }\r\n";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private string Definition => Path.Combine(_directory.FullName, "scenario.json");
    private string Backup => Definition + ".commit.bak";
    private string Draft => Definition + ".commit.draft";

    [TestCleanup]
    public void Cleanup() => _directory.Delete(recursive: true);

    private (string Expected, string Version) Replace(bool externalEdit)
    {
        File.WriteAllText(Definition, Original);
        var temporary = Definition + ".commit.tmp";
        File.WriteAllText(temporary, Submitted);
        var version = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temporary)));
        var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Definition)));
        // Reproduce the final check/replace window without scheduling a racing thread.
        if (externalEdit) File.WriteAllText(Definition, External);
        File.Replace(temporary, Definition, Backup);
        return (expected, version);
    }

    [TestMethod]
    public void ConfirmDefinitionReplacement_UnchangedOriginal_KeepsOnlyCommittedDefinition()
    {
        var (expected, version) = Replace(externalEdit: false);
        CustomScenarioManger.ConfirmDefinitionReplacement(Definition, Backup, expected, version);

        Assert.AreEqual(Submitted, File.ReadAllText(Definition));
        Assert.HasCount(1, _directory.GetFiles());
    }

    [TestMethod]
    public void ConfirmDefinitionReplacement_ExternalEdit_RestoresExactBytesAndRetainsDraft()
    {
        var (expected, version) = Replace(externalEdit: true);
        var failure = Assert.ThrowsExactly<IOException>(() =>
            CustomScenarioManger.ConfirmDefinitionReplacement(Definition, Backup, expected, version));

        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(External), File.ReadAllBytes(Definition));
        Assert.AreEqual(Submitted, File.ReadAllText(Draft));
        StringAssert.Contains(failure.Message, Draft);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ConfirmDefinitionReplacement_LaterWrite_KeepsLatestFileAndDisplacedVersion(bool externalEdit)
    {
        var (expected, version) = Replace(externalEdit);
        File.WriteAllText(Definition, "later edit");
        var failure = Assert.ThrowsExactly<IOException>(() =>
            CustomScenarioManger.ConfirmDefinitionReplacement(Definition, Backup, expected, version));

        Assert.AreEqual("later edit", File.ReadAllText(Definition));
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(externalEdit ? External : Original), File.ReadAllBytes(Backup));
        StringAssert.Contains(failure.Message, Backup);
    }

    [TestMethod]
    public void ConfirmDefinitionReplacement_LaterDeletion_DoesNotRecreateFileOrDiscardBackup()
    {
        var (expected, version) = Replace(externalEdit: true);
        File.Delete(Definition);
        var failure = Assert.ThrowsExactly<IOException>(() =>
            CustomScenarioManger.ConfirmDefinitionReplacement(Definition, Backup, expected, version));

        Assert.IsFalse(File.Exists(Definition));
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(External), File.ReadAllBytes(Backup));
        StringAssert.Contains(failure.Message, Backup);
    }

    [TestMethod]
    public void ConfirmDefinitionReplacement_RecoveryMoveBlocked_PreservesAllFilesAndReportsBackup()
    {
        var (expected, version) = Replace(externalEdit: true);
        File.WriteAllText(Draft, "occupied");
        var failure = Assert.ThrowsExactly<IOException>(() =>
            CustomScenarioManger.ConfirmDefinitionReplacement(Definition, Backup, expected, version));

        Assert.AreEqual(Submitted, File.ReadAllText(Definition));
        Assert.AreEqual("occupied", File.ReadAllText(Draft));
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(External), File.ReadAllBytes(Backup));
        StringAssert.Contains(failure.Message, Backup);
    }
}
