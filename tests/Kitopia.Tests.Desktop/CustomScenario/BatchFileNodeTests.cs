using KitopiaEx.CustomScenarioMethods;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class BatchFileNodeTests
{
    private readonly FileManagementNodes _files = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("KitopiaBatchFiles-");

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private string CreateFile(string name, string content)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    [TestMethod]
    public void FilterImages_MixedSelection_KeepsSupportedFilesInOrderIncludingDuplicates()
    {
        var photo = CreateFile("photo.JpEg", "photo");
        var picture = CreateFile("picture.avif", "picture");
        var text = CreateFile("notes.txt", "notes");
        var folder = _root.CreateSubdirectory("folder.png").FullName;
        CreateFile(Path.Combine("folder.png", "nested.webp"), "nested");
        var missing = Path.Combine(_root.FullName, "missing.bmp");

        var images = _files.FilterImages([folder, picture, text, missing, photo, picture]);

        CollectionAssert.AreEqual(new[] { picture, photo, picture }, images.ToArray());
        Assert.HasCount(0, _files.FilterImages([text, folder, missing]));
        Assert.HasCount(0, _files.FilterImages([]));
    }

    [TestMethod]
    public void MoveMany_FilteredOriginals_CreatesArchiveAndLeavesOtherFilesInPlace()
    {
        var first = CreateFile("a.png", "first");
        var second = CreateFile("b.JPG", "second");
        var notes = CreateFile("notes.txt", "notes");
        var images = _files.FilterImages([second, notes, first]);
        var compressed = CreateFile("b.webp", "compressed");
        var archive = Path.Combine(_root.FullName, "archive", "originals");

        var moved = _files.MoveMany(images, Path.Combine(archive, "."));

        CollectionAssert.AreEqual(new[] { Path.Combine(archive, "b.JPG"), Path.Combine(archive, "a.png") }, moved.ToArray());
        Assert.AreEqual("second", File.ReadAllText(moved[0]));
        Assert.AreEqual("first", File.ReadAllText(moved[1]));
        Assert.IsFalse(File.Exists(first));
        Assert.IsFalse(File.Exists(second));
        Assert.AreEqual("notes", File.ReadAllText(notes));
        Assert.AreEqual("compressed", File.ReadAllText(compressed));
    }

    [TestMethod]
    public void MoveMany_InvalidBatch_RejectsBeforeCreatingArchiveOrMovingAnyFile()
    {
        var first = CreateFile("photo.png", "first");
        var folder = _root.CreateSubdirectory("other").FullName;
        var sameName = CreateFile(Path.Combine("other", "photo.png"), "second");
        var alias = Path.Combine(folder, "..", "photo.png");
        var archive = Path.Combine(_root.FullName, "archive");

        Assert.ThrowsExactly<ArgumentException>(() => _files.MoveMany([], archive));
        Assert.ThrowsExactly<ArgumentException>(() => _files.MoveMany([first], " "));
        Assert.ThrowsExactly<FileNotFoundException>(() => _files.MoveMany([first, folder], archive));
        Assert.ThrowsExactly<FileNotFoundException>(() => _files.MoveMany([first, Path.Combine(folder, "missing")], archive));
        Assert.ThrowsExactly<IOException>(() => _files.MoveMany([first, alias], archive));
        Assert.ThrowsExactly<IOException>(() => _files.MoveMany([first, sameName], archive));
        Assert.ThrowsExactly<IOException>(() => _files.MoveMany([first], _root.FullName));

        Assert.IsFalse(Directory.Exists(archive));
        Assert.AreEqual("first", File.ReadAllText(first));
        Assert.AreEqual("second", File.ReadAllText(sameName));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MoveMany_ExistingDestination_PreservesFilesAndFolders(bool folder)
    {
        var first = CreateFile("a.txt", "first");
        var second = CreateFile("b.png", "second");
        var archive = _root.CreateSubdirectory("archive");
        var conflict = Path.Combine(archive.FullName, "b.png");
        if (folder) Directory.CreateDirectory(conflict);
        var existing = folder ? Path.Combine(conflict, "keep.txt") : conflict;
        File.WriteAllText(existing, "keep");

        var error = Assert.ThrowsExactly<IOException>(() => _files.MoveMany([first, second], archive.FullName));

        StringAssert.Contains(error.Message, conflict);
        Assert.IsFalse(Path.Exists(Path.Combine(archive.FullName, "a.txt")));
        Assert.AreEqual("first", File.ReadAllText(first));
        Assert.AreEqual("second", File.ReadAllText(second));
        Assert.AreEqual("keep", File.ReadAllText(existing));
    }

    [TestMethod]
    public void MoveMany_DestinationAppearsAfterCheck_RollsBackEarlierMoveAndPreservesNewFile()
    {
        var first = CreateFile("a.png", "first");
        var second = CreateFile("b.png", "second");
        var third = CreateFile("c.png", "third");
        var archive = _root.CreateSubdirectory("archive").FullName;
        var conflict = Path.Combine(archive, "b.png");
        var paths = new LateConflictPaths([first, second, third], conflict);

        var error = Assert.ThrowsExactly<IOException>(() => _files.MoveMany(paths, archive));

        StringAssert.Contains(error.Message, second);
        Assert.IsInstanceOfType<string[]>(error.Data["UnrestoredPaths"]);
        Assert.HasCount(0, (string[])error.Data["UnrestoredPaths"]!);
        Assert.AreEqual("first", File.ReadAllText(first));
        Assert.AreEqual("second", File.ReadAllText(second));
        Assert.AreEqual("third", File.ReadAllText(third));
        CollectionAssert.AreEqual(new[] { conflict }, Directory.GetFiles(archive));
        Assert.AreEqual("keep", File.ReadAllText(conflict));
    }

    [TestMethod]
    public void BatchNodes_CancelledBeforeStart_LeaveFilesInPlace()
    {
        var source = CreateFile("original.png", "original");
        var archive = Path.Combine(_root.FullName, "archive");
        var ct = new CancellationToken(true);

        Assert.ThrowsExactly<OperationCanceledException>(() => _files.FilterImages([source], ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => _files.MoveMany([source], archive, ct));

        Assert.IsFalse(Directory.Exists(archive));
        Assert.AreEqual("original", File.ReadAllText(source));
    }

    // Introduce a conflict while the last input is read, after the second destination was checked.
    private sealed class LateConflictPaths(string[] paths, string conflict) : IReadOnlyList<string>
    {
        public int Count => paths.Length;
        public string this[int index]
        {
            get
            {
                if (index == Count - 1) File.WriteAllText(conflict, "keep");
                return paths[index];
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
