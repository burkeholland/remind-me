using Reminders.Infrastructure;

namespace Reminders.Tests;

[TestClass]
public sealed class AppPathsTests
{
    [TestMethod]
    public void PortableWorkerTakesPrecedenceOverDevelopmentEnvironment()
    {
        WithDirectory(root =>
        {
            CreateFile(root, "python", "python.exe");
            CreateFile(root, "worker", "runtime.py");
            CreateFile(root, ".venv-x64", "Scripts", "python.exe");

            var worker = AppPaths.LocateWorker(root);

            Assert.AreEqual(Path.Combine(root, "python", "python.exe"), worker.Python);
            Assert.AreEqual(root, worker.WorkerRoot);
        });
    }

    [TestMethod]
    public void IncompletePortableWorkerDoesNotUseAnUnrelatedDevelopmentRuntime()
    {
        WithDirectory(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "python"));
            CreateFile(root, "worker", "runtime.py");
            CreateFile(root, ".venv-x64", "Scripts", "python.exe");

            var error = Assert.ThrowsExactly<InvalidOperationException>(
                () => AppPaths.LocateWorker(root));

            StringAssert.Contains(error.Message, "Extract the entire download");
        });
    }

    [TestMethod]
    public void DeveloperWorkerIsFoundFromNestedBuildOutput()
    {
        WithDirectory(root =>
        {
            CreateFile(root, ".venv-x64", "Scripts", "python.exe");
            CreateFile(root, "worker", "runtime.py");
            var output = Directory.CreateDirectory(Path.Combine(root, "bin", "Debug"));

            var worker = AppPaths.LocateWorker(output.FullName);

            Assert.AreEqual(Path.Combine(root, ".venv-x64", "Scripts", "python.exe"), worker.Python);
            Assert.AreEqual(root, worker.WorkerRoot);
        });
    }

    private static void CreateFile(string root, params string[] parts)
    {
        var path = Path.Combine([root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private static void WithDirectory(Action<string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"remind-me-paths-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            test(directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
