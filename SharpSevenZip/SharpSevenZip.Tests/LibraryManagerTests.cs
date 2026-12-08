using SharpSevenZip.Exceptions;

namespace SharpSevenZip.Tests;

[TestFixture]
public class LibraryManagerTests : TestBase
{
    [Test]
    public void SetNonExistant7zDllLocationTest()
    {
        Assert.Throws<SharpSevenZipLibraryException>((Action)(() => SharpSevenZipLibraryManager.SetLibraryPath("null")));
    }

    [TestCase(System.Runtime.InteropServices.Architecture.X86, "x86")]
    [TestCase(System.Runtime.InteropServices.Architecture.X64, "x64")]
    [TestCase(System.Runtime.InteropServices.Architecture.Arm64, "arm64")]
    public void GetArchitectureDirectorySelectsMatchingNativeLibrary(
        System.Runtime.InteropServices.Architecture architecture, string expectedDirectory)
    {
        Assert.That(SharpSevenZipLibraryManager.GetArchitectureDirectory(architecture), Is.EqualTo(expectedDirectory));
    }

    [Test]
    public void CurrentLibraryFeaturesTest()
    {
        var features = SharpSevenZipBase.CurrentLibraryFeatures;

        // Exercising more code paths...
        features = SharpSevenZipLibraryManager.CurrentLibraryFeatures;

        Assert.Multiple((Action)delegate
        {
            Assert.That(features.HasFlag(LibraryFeature.ExtractAll), Is.True);
            Assert.That(features.HasFlag(LibraryFeature.CompressAll), Is.True);
            Assert.That(features.HasFlag(LibraryFeature.Modify), Is.True);
        });
    }
}
