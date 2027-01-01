using Kitopia.Mobile.Services;

namespace KitopiaTest.Mobile;

[TestClass]
public sealed class MobileReceiveSavePathResolverTests
{
    [TestMethod]
    public void ResolveIncomingPath_UsesAppIncomingFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kitopia-mobile-save-{Guid.NewGuid():N}");

        try
        {
            var path = MobileReceiveSavePathResolver.ResolveIncomingPath(root, "sample.bin");

            Assert.AreEqual(
                Path.Combine(root, "Incoming", "sample.bin"),
                path);
            Assert.IsTrue(Directory.Exists(Path.Combine(root, "Incoming")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    [DataRow(@"..\unsafe?.txt", "unsafe_.txt")]
    [DataRow("../folder/a\u0001:b.bin...", "a__b.bin")]
    [DataRow(" ", "received-file")]
    [DataRow("..", "received-file")]
    [DataRow("folder/", "received-file")]
    public void ResolveIncomingPath_SanitizesUnsafeFileName(string suggestedName, string expectedName)
    {
        var root = Path.Combine(Path.GetTempPath(), $"kitopia-mobile-save-{Guid.NewGuid():N}");

        try
        {
            var path = MobileReceiveSavePathResolver.ResolveIncomingPath(root, suggestedName);

            Assert.AreEqual(
                Path.Combine(root, "Incoming", expectedName),
                path);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
