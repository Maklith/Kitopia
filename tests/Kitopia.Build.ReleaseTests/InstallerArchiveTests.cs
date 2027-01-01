using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class InstallerArchiveTests
{
    [TestMethod]
    public void CreateInstallerArchives_SplitsOnlyTopLevelDirectoriesAndReplacesOldArchives()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var published = root.CreateSubdirectory("windows");
            var assets = root.CreateSubdirectory("installer_assets");
            foreach (var name in new[] { "plugins.zip", "Ocr.zip", "App.zip" })
                File.WriteAllText(Path.Combine(assets.FullName, name), "stale");
            string[] files = ["Kitopia.exe", "plugins/tool/plugin.dll", "Ocr/模型.onnx", "data/plugins/file", "data/Ocr/file"];
            foreach (var path in files)
            {
                var source = Path.Combine(published.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                File.WriteAllText(source, path);
            }
            published.CreateSubdirectory("plugins/empty");
            published.CreateSubdirectory("data/empty");

            Build.CreateInstallerArchives(published.FullName, assets.FullName);

            Check("App", "", "Kitopia.exe", "data/plugins/file", "data/Ocr/file", "data/empty/");
            Check("plugins", "plugins/", "tool/plugin.dll", "empty/");
            Check("Ocr", "Ocr/", "模型.onnx");
            foreach (var path in files)
                Assert.AreEqual(path, File.ReadAllText(Path.Combine(published.FullName, path)));

            void Check(string name, string prefix, params string[] entries)
            {
                using var archive = ZipFile.OpenRead(Path.Combine(assets.FullName, name + ".zip"));
                CollectionAssert.AreEquivalent(entries, archive.Entries.Select(entry => entry.FullName).ToArray());
                foreach (var entry in archive.Entries.Where(entry => entry.Name.Length != 0))
                {
                    Assert.AreEqual(entry.Length, entry.CompressedLength);
                    using var reader = new StreamReader(entry.Open());
                    Assert.AreEqual(prefix + entry.FullName, reader.ReadToEnd());
                }
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    [DataRow("plugins")]
    [DataRow("Ocr")]
    public void CreateInstallerArchives_MissingRequiredDirectory_Fails(string missing)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var published = root.CreateSubdirectory("windows");
            published.CreateSubdirectory(missing == "plugins" ? "Ocr" : "plugins");
            var assets = root.CreateSubdirectory("installer_assets");
            Assert.ThrowsExactly<DirectoryNotFoundException>(() =>
                Build.CreateInstallerArchives(published.FullName, assets.FullName));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
